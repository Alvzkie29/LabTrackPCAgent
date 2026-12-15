using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;

namespace LabTrackAgent.Services;

/// <summary>
/// The NetBird private network, when NetBird is installed on this computer (LabTrack Setup can install it).
/// NetBird gives every enrolled computer a fixed 100.x.y.z address that works on any network with internet.
/// When the Server or Master PC stops answering at its LAN address, those addresses are tried as well; the
/// LabTrack certificate check still decides which computer is the real Server or Master PC.
/// Peer names are not used: on Windows they only resolve when DNS is configured in the NetBird console.
/// </summary>
public static class NetBirdPeers
{
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(8);

    /// <summary>netbird.exe, or null when NetBird is not installed.</summary>
    public static string? ExePath
    {
        get
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NetBird", "netbird.exe");
            return File.Exists(path) ? path : null;
        }
    }

    /// <summary>The NetBird addresses of this computer's peers (and its own), or none when NetBird is off.</summary>
    public static async Task<IEnumerable<string>> AddressesAsync(CancellationToken cancellationToken = default)
    {
        var status = await StatusAsync(cancellationToken);
        return status?.Addresses ?? [];
    }

    /// <summary>Reads "netbird status --json". Null when NetBird is not installed, not running, or not answering.</summary>
    public static async Task<NetBirdStatus?> StatusAsync(CancellationToken cancellationToken = default)
    {
        if (ExePath is not { } exe) return null;
        try
        {
            var output = await RunAsync(exe, ["status", "--json"], StatusTimeout, cancellationToken);
            return output.ExitCode == 0 ? Parse(output.Text) : null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Collects every "netbirdIp" in the status, wherever it is nested, so a change in how NetBird arranges its
    /// output does not break this. The one at the top level is this computer's own address.
    /// </summary>
    public static NetBirdStatus? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            string? own = null;
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.NameEquals("netbirdIp") && property.Value.ValueKind == JsonValueKind.String)
                        own = Address(property.Value.GetString());
            var all = new List<string>();
            Collect(document.RootElement, all);
            return new NetBirdStatus(own, all.Distinct().ToList());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Collect(JsonElement element, List<string> addresses)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.Equals("netbirdIp", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    {
                        if (Address(property.Value.GetString()) is { } address) addresses.Add(address);
                    }
                    else Collect(property.Value, addresses);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Collect(item, addresses);
                break;
        }
    }

    /// <summary>"100.92.10.4/16" becomes "100.92.10.4"; anything that is not an IPv4 address is ignored.</summary>
    private static string? Address(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Split('/')[0].Trim();
        return IPAddress.TryParse(text, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? text : null;
    }

    public static async Task<(int ExitCode, string Text)> RunAsync(string exe, IEnumerable<string> arguments, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{exe} did not start.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var errors = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, (await output + Environment.NewLine + await errors).Trim());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"{Path.GetFileName(exe)} did not finish within {timeout.TotalSeconds:0} seconds.");
        }
    }
}

/// <summary>This computer's own NetBird address (null if unknown) and every NetBird address in the status.</summary>
public sealed record NetBirdStatus(string? OwnAddress, IReadOnlyList<string> Addresses);
