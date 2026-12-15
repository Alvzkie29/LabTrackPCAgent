using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace LabTrackAgent.Services;

/// <summary>
/// Connects to the Server or Master PC over IPv4 first. A computer name on the lab network can also
/// return an IPv6 link-local address that LabTrack does not listen on; Windows Firewall drops those
/// attempts silently, and the default connection would wait on it until the request timed out.
/// </summary>
public static class Ipv4FirstConnector
{
    private static readonly TimeSpan PerAddress = TimeSpan.FromSeconds(5); // slow Wi-Fi or a VPN relay can need a few seconds

    public static SocketsHttpHandler CreateHandler() => new()
    {
        ConnectCallback = ConnectAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2) // picks up a changed address
    };

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken);
        Exception? last = null;
        foreach (var address in addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(PerAddress);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), attempt.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception error) when (error is SocketException || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                socket.Dispose();
                last = error;
            }
        }
        throw new HttpRequestException(HttpRequestError.ConnectionError, $"Could not connect to {endpoint.Host}:{endpoint.Port}.", last);
    }
}
