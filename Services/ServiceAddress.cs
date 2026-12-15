using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LabTrackAgent.Services;

/// <summary>
/// The address of one LabTrack computer (the Server or the Master PC) that follows it to a new IP
/// address. When the installed address stops answering, for example after reconnecting to a phone
/// hotspot, it looks for the computer: first by the names in its certificate, then across this PC's
/// local network. A computer only counts as found when it presents the same trusted LabTrack
/// certificate, so another device on the network can't pretend to be the Server.
/// </summary>
public sealed class ServiceAddress
{
    /// <summary>A failed search is not repeated sooner than this, so a dead network isn't scanned on every click.</summary>
    private static readonly TimeSpan RetryFailedSearchAfter = TimeSpan.FromSeconds(20);

    private readonly Uri _configured;
    private readonly string _healthPath;
    private readonly Func<X509Certificate2, SslPolicyErrors, bool> _accepts;
    private readonly Func<IEnumerable<string>> _extraNames;
    private readonly Func<CancellationToken, Task<IEnumerable<string>>>? _extraAddresses;
    private readonly string? _saveFile;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastSearchUtc = DateTime.MinValue;
    private bool _lastSearchFound;
    private volatile Uri _current;

    public ServiceAddress(string name, Uri configured, string healthPath,
        Func<X509Certificate2, SslPolicyErrors, bool> accepts, Func<IEnumerable<string>>? extraNames = null, string? saveFile = null,
        Func<CancellationToken, Task<IEnumerable<string>>>? extraAddresses = null)
    {
        Name = name;
        _configured = configured.AbsoluteUri.EndsWith('/') ? configured : new Uri(configured.AbsoluteUri + "/");
        _healthPath = healthPath;
        _accepts = accepts;
        _extraNames = extraNames ?? (() => []);
        _extraAddresses = extraAddresses;
        _saveFile = saveFile;
        _current = _configured;
        Load();
    }

    /// <summary>"Server" or "Master PC", for messages.</summary>
    public string Name { get; }

    /// <summary>The address in use now: the installed one, or where the computer was last found.</summary>
    public Uri Current => _current;

    /// <summary>True when the computer is being reached somewhere other than its installed address.</summary>
    public bool Moved => !SameHost(_current, _configured);

    /// <summary>Points a request built on the installed address at the current one.</summary>
    public Uri Rewrite(Uri requestUri)
    {
        var current = _current;
        if (SameHost(current, _configured) || !SameHost(requestUri, _configured)) return requestUri;
        return new UriBuilder(requestUri) { Host = current.Host, Port = current.Port }.Uri;
    }

    /// <summary>TLS check for every connection to this computer. Learns the computer's names from its certificate.</summary>
    public bool Validate(X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate is null) return false;
        using var cert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        if (!_accepts(cert, errors)) return false;
        var learned = false;
        foreach (var name in DnsNames(cert))
            if (!name.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !name.Contains('*')) learned |= _names.TryAdd(name, 0);
        if (learned) Save();
        return true;
    }

    /// <summary>
    /// Looks for the computer after its address stopped answering. True when a working address is set
    /// (possibly the same one, if it came back); the caller should then try again.
    /// </summary>
    public async Task<bool> TryFindAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Another request may have just searched: reuse its answer instead of scanning again.
            if (DateTime.UtcNow - _lastSearchUtc < RetryFailedSearchAfter && (!_lastSearchFound || DateTime.UtcNow - _lastSearchUtc < TimeSpan.FromSeconds(3)))
                return _lastSearchFound;

            var port = _configured.Port;
            // 1. Addresses and names it is known by: installed, last working, and the names in its certificate.
            var known = new[] { _configured.Host, _current.Host }.Concat(_names.Keys).Concat(_extraNames())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // 2. At the same time, every address on this PC's local network that has the port open.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var byName = FirstWorkingAsync(known, port, stop.Token);
            var byScan = Task.Run(async () =>
                await FirstWorkingAsync(await OpenPortsOnLocalNetworkAsync(port, stop.Token), port, stop.Token), stop.Token);
            // 3. At the same time, other addresses it may have, such as its NetBird address (see NetBirdPeers).
            var byExtra = _extraAddresses is null ? Task.FromResult<string?>(null) : Task.Run(async () =>
                await FirstWorkingAsync((await _extraAddresses(stop.Token)).Except(known, StringComparer.OrdinalIgnoreCase).ToList(),
                    port, stop.Token), stop.Token);
            string? found = null;
            try
            {
                var searches = new List<Task<string?>> { byName, byScan, byExtra };
                while (found is null && searches.Count > 0)
                {
                    var first = await Task.WhenAny(searches);
                    searches.Remove(first);
                    found = await first;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            stop.Cancel();

            _lastSearchUtc = DateTime.UtcNow;
            _lastSearchFound = found is not null;
            if (found is null) return false;
            var next = new UriBuilder(_configured) { Host = found }.Uri;
            if (!SameHost(next, _current))
            {
                _current = next;
                Save();
            }
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> FirstWorkingAsync(IReadOnlyCollection<string> hosts, int port, CancellationToken cancellationToken)
    {
        if (hosts.Count == 0) return null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = hosts.Select(async host => await WorksAsync(host, port, stop.Token) ? host : null).ToList();
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            if (await done is { } host)
            {
                stop.Cancel();
                return host;
            }
        }
        return null;
    }

    private async Task<bool> WorksAsync(string host, int port, CancellationToken cancellationToken)
    {
        var handler = Ipv4FirstConnector.CreateHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => Validate(certificate, errors);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            var baseUri = new UriBuilder(_configured) { Host = host, Port = port }.Uri;
            using var response = await client.GetAsync(new Uri(baseUri, _healthPath), cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or UriFormatException)
        {
            return false;
        }
    }

    /// <summary>Addresses on this PC's own networks (at most a /24 each) that accept a connection on the port.</summary>
    private static async Task<IReadOnlyCollection<string>> OpenPortsOnLocalNetworkAsync(int port, CancellationToken cancellationToken)
    {
        var candidates = LocalNetworkAddresses().Take(1024).ToList();
        var open = new ConcurrentBag<string>();
        using var limit = new SemaphoreSlim(128);
        await Task.WhenAll(candidates.Select(async address =>
        {
            await limit.WaitAsync(cancellationToken);
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(1200));
                await socket.ConnectAsync(new IPEndPoint(address, port), attempt.Token);
                open.Add(address.ToString());
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException) { }
            finally { limit.Release(); }
        }));
        return open;
    }

    private static IEnumerable<IPAddress> LocalNetworkAddresses()
    {
        var seen = new HashSet<uint>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var bytes = unicast.Address.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254) continue; // no DHCP answer: not a real network
                var prefix = Math.Max(unicast.PrefixLength, 24); // a big school network: just this PC's /24
                if (prefix > 30) continue;
                var ip = (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8 | bytes[3];
                var mask = uint.MaxValue << (32 - prefix);
                var network = ip & mask;
                var size = ~mask + 1;
                for (uint i = 1; i < size - 1; i++)
                {
                    var host = network + i;
                    if (!seen.Add(host)) continue;
                    yield return new IPAddress(new[] { (byte)(host >> 24), (byte)(host >> 16), (byte)(host >> 8), (byte)host });
                }
            }
        }
    }

    public static IEnumerable<string> DnsNames(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames());

    private static bool SameHost(Uri a, Uri b) =>
        a.Port == b.Port && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);

    private sealed record Saved(string? Configured, string? Current, List<string>? Names);

    private void Load()
    {
        if (_saveFile is null) return;
        try
        {
            if (!File.Exists(_saveFile)) return;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_saveFile));
            if (saved is null) return;
            foreach (var name in saved.Names ?? []) _names.TryAdd(name, 0);
            // A reinstall to another address starts fresh instead of following an old move.
            if (saved.Configured == _configured.AbsoluteUri && Uri.TryCreate(saved.Current, UriKind.Absolute, out var current))
                _current = current;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void Save()
    {
        if (_saveFile is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_saveFile)!);
            File.WriteAllText(_saveFile, JsonSerializer.Serialize(new Saved(_configured.AbsoluteUri, _current.AbsoluteUri, _names.Keys.ToList())));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Sends each request to where the computer is now, which may differ from its installed address.</summary>
public sealed class FollowAddressHandler(ServiceAddress address) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri) request.RequestUri = address.Rewrite(uri);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>Which certificates a student PC accepts when the Server or Master PC answers at a new address.</summary>
public static class LabTrackCertificates
{
    private static readonly ConcurrentDictionary<string, bool> TrustedRoots = new();

    /// <summary>
    /// A normal valid certificate, or one whose only problem is that it names the old address and which
    /// this PC trusts directly (LabTrack Setup adds the Server's and Master PC's certificates to the
    /// trusted roots). Holding that exact certificate's private key proves it is the same computer.
    /// </summary>
    public static bool Accepts(X509Certificate2 cert, SslPolicyErrors errors) =>
        errors == SslPolicyErrors.None
        || (errors == SslPolicyErrors.RemoteCertificateNameMismatch && IsTrustedRoot(cert)
            && cert.NotBefore <= DateTime.Now && cert.NotAfter > DateTime.Now);

    private static bool IsTrustedRoot(X509Certificate2 cert) => TrustedRoots.GetOrAdd(cert.Thumbprint, _ =>
    {
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            try
            {
                using var store = new X509Store(StoreName.Root, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var match in store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, validOnly: false))
                    using (match)
                        if (match.RawDataMemory.Span.SequenceEqual(cert.RawDataMemory.Span)) return true;
            }
            catch (System.Security.Cryptography.CryptographicException) { }
        }
        return false;
    });

    /// <summary>Computer names of the LabTrack certificates this PC trusts (self-signed, issued for localhost too).</summary>
    public static IEnumerable<string> TrustedComputerNames()
    {
        var names = new List<string>();
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            foreach (var cert in store.Certificates)
                using (cert)
                {
                    if (cert.Subject != cert.Issuer || cert.NotAfter < DateTime.Now) continue;
                    var dns = ServiceAddress.DnsNames(cert).ToList();
                    if (!dns.Contains("localhost", StringComparer.OrdinalIgnoreCase)) continue;
                    names.AddRange(dns.Where(n => !n.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !n.Contains('*')));
                }
        }
        catch (System.Security.Cryptography.CryptographicException) { }
        return names.Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
