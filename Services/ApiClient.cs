using System.IO;
using LabTrackAgent.Models;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
namespace LabTrackAgent.Services;

/// <summary>The outcome of one API call. Unreachable means the server could not be contacted at all.</summary>
public class ApiResult<T>
{
    public bool Success { get; init; }
    public bool Unreachable { get; init; }
    public T? Data { get; init; }
    public string? Error { get; init; }
}

public enum ConnectionState { Connected, FoundAtNewAddress, NotConnected }

public class ApiClient
{
    private readonly HttpClient _http;
    private readonly HttpClient? _master;
    private readonly ServiceAddress _server;
    private readonly ServiceAddress? _masterAddress;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan DelayBetweenAttempts = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long one request may take, including the secure handshake. Slow Wi-Fi, a busy hotspot or a
    /// relayed VPN connection can take several seconds, so this is generous; an address that is simply
    /// gone still fails fast, because connecting has its own shorter limit (see Ipv4FirstConnector).
    /// </summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    public ApiClient(AgentConfig config)
    {
        // The trailing slash matters: without it, "agent/options" would replace the last part
        // of the base address (".../api") instead of being added after it.
        // IPv4 first: see Ipv4FirstConnector.
        // Both follow their computer to a new IP address (see ServiceAddress); where it was last found is
        // remembered in ProgramData, so a restarted agent goes straight there. When NetBird is installed on
        // this PC, the computer is also looked for at its NetBird address, so the LAN is used when it works
        // and NetBird when it doesn't (see NetBirdPeers).
        var saveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LabTrack", "Agent");
        var serverBase = new Uri(config.ApiBaseUrl.TrimEnd('/') + "/");
        _server = new ServiceAddress("Server", serverBase, "agent/health", LabTrackCertificates.Accepts,
            LabTrackCertificates.TrustedComputerNames, Path.Combine(saveFolder, "server-address.json"), NetBirdPeers.AddressesAsync);
        _http = new HttpClient(Follow(_server))
        {
            BaseAddress = serverBase,
            Timeout = RequestTimeout
        };
        if (!string.IsNullOrWhiteSpace(config.MasterPcUrl))
        {
            var masterBase = new Uri(config.MasterPcUrl.TrimEnd('/') + "/");
            _masterAddress = new ServiceAddress("Master PC", masterBase, "health", LabTrackCertificates.Accepts,
                LabTrackCertificates.TrustedComputerNames, Path.Combine(saveFolder, "master-address.json"), NetBirdPeers.AddressesAsync);
            _master = new HttpClient(Follow(_masterAddress))
            {
                BaseAddress = masterBase,
                Timeout = RequestTimeout
            };
        }
    }

    /// <summary>Raised while the Server or Master PC is being looked for at a new address, with a message for the screen.</summary>
    public event Action<string>? Searching;

    /// <summary>Where the Server is being reached now (it changes if the Server moved to a new IP address).</summary>
    public ServiceAddress Server => _server;

    private static HttpMessageHandler Follow(ServiceAddress address)
    {
        var handler = Ipv4FirstConnector.CreateHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => address.Validate(certificate, errors);
        return new FollowAddressHandler(address) { InnerHandler = handler };
    }

    /// <summary>Checks the credentials through the same endpoint the dashboard uses, then keeps the token.</summary>
    public async Task<ApiResult<AuthResponse>> LoginAsync(string identifier, string password)
    {
        var result = await SendAsync<AuthResponse>(() => _http.PostAsJsonAsync(
            "auth/login", new LoginRequest { Identifier = identifier, Password = password }));

        if (result.Success && result.Data is not null)
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.Data.Token);

        return result;
    }

    public Task<ApiResult<AttendanceOptions>> GetOptionsAsync(string pcIdentifier) =>
        SendAsync<AttendanceOptions>(() =>
            _http.GetAsync($"agent/options?pcIdentifier={Uri.EscapeDataString(pcIdentifier)}"));

    public Task<ApiResult<ConfirmResponse>> ConfirmAsync(string pcIdentifier, int sectionId) =>
        SendAsync<ConfirmResponse>(() => _http.PostAsJsonAsync(
            "agent/confirm", new ConfirmRequest { PcIdentifier = pcIdentifier, SectionId = sectionId }));
    public Task<ApiResult<MessageResponse>> ChangePasswordAsync(string currentPassword, string newPassword) =>
    SendAsync<MessageResponse>(() => _http.PostAsJsonAsync(
        "auth/change-password",
        new ChangePasswordRequest { CurrentPassword = currentPassword, NewPassword = newPassword }));

    /// <summary>Staff only: unlocks this PC for maintenance. The server writes it to the audit log.</summary>
    public Task<ApiResult<MessageResponse>> StaffUnlockAsync(string pcIdentifier) =>
        SendAsync<MessageResponse>(() => _http.PostAsJsonAsync(
            "agent/staff-unlock", new { PcIdentifier = pcIdentifier }));
    // ---------- Master PC fallback (used only when the server cannot be reached) ----------

    public bool HasMasterPc => _master is not null;

    public Task<ApiResult<OfflineOptions>> OfflineOptionsAsync(string identifier, string password, string pcIdentifier) =>
        SendAsync<OfflineOptions>(() => _master!.PostAsJsonAsync(
            "offline/options", new { Identifier = identifier, Password = password, PcIdentifier = pcIdentifier }),
            _masterAddress!);

    public Task<ApiResult<ConfirmResponse>> OfflineConfirmAsync(
        string identifier, string password, string pcIdentifier, int sectionId) =>
        SendAsync<ConfirmResponse>(() => _master!.PostAsJsonAsync(
            "offline/confirm",
            new { Identifier = identifier, Password = password, PcIdentifier = pcIdentifier, SectionId = sectionId }),
            _masterAddress!);

    /// <summary>Forgets the token, for example when the student cancels or the session ends.</summary>
    public void ClearSession() => _http.DefaultRequestHeaders.Authorization = null;

    /// <summary>
    /// Checks the Server, and looks for it on the network if its address stopped answering.
    /// Used by the sign-in screen to show whether this PC is connected.
    /// </summary>
    public async Task<ConnectionState> CheckServerAsync()
    {
        if (await IsApiReachableAsync()) return ConnectionState.Connected;
        Searching?.Invoke("Looking for the LabTrack Server on this network...");
        var before = _server.Current;
        if (await _server.TryFindAsync() && await IsApiReachableAsync())
            return _server.Current == before ? ConnectionState.Connected : ConnectionState.FoundAtNewAddress;
        return ConnectionState.NotConnected;
    }

    public async Task<bool> IsApiReachableAsync()
    {
        try
        {
            using var response = await _http.GetAsync("agent/health");
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sends a request and tries up to 3 times, but only when the server can't be reached
    /// (network error or timeout): the same address again, then wherever the computer is found. A real answer from the server, even an error, is returned
    /// immediately. Login and confirm are safe to repeat, because the server ignores duplicates.
    /// </summary>
    private Task<ApiResult<T>> SendAsync<T>(Func<Task<HttpResponseMessage>> send) => SendAsync<T>(send, _server);

    private async Task<ApiResult<T>> SendAsync<T>(Func<Task<HttpResponseMessage>> send, ServiceAddress address)
    {
        Exception? lastError = null;
        var searched = false;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var response = await send();

                if (response.IsSuccessStatusCode)
                {
                    var data = await response.Content.ReadFromJsonAsync<T>();
                    return new ApiResult<T> { Success = true, Data = data };
                }

                var body = (await response.Content.ReadAsStringAsync()).Trim();
                if (body.StartsWith('['))
                {
                    try
                    {
                        var items = JsonSerializer.Deserialize<List<string>>(body);
                        if (items is { Count: > 0 }) body = string.Join(" ", items);
                    }
                    catch (JsonException) { /* keep the raw text */ }
                }
                else if (body.StartsWith('{'))
                {
                    // { "message": "..." } from LabTrack, or ProblemDetails { "title": "..." }.
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        body = doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()!
                            : doc.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()!
                            : "";
                    }
                    catch (JsonException) { body = ""; }
                }
                body = body.Trim('"');
                return new ApiResult<T> { Error = string.IsNullOrWhiteSpace(body) || body.StartsWith('<') || (int)response.StatusCode >= 500
                    ? ConnectionMessages.ForStatus(response.StatusCode) : body };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastError = ex;
                // A single failure is often just a slow or briefly dropped network: try the same address once more first.
                if (attempt == 1)
                {
                    await Task.Delay(DelayBetweenAttempts);
                    continue;
                }
                // Failing again may mean the computer got a new IP address: look for it once, then retry there.
                if (!searched)
                {
                    searched = true;
                    Searching?.Invoke($"Can't reach the LabTrack {address.Name} at its usual address. Looking for it on this network...");
                    if (await address.TryFindAsync()) continue;
                    break; // it was looked for everywhere on this network: trying the same address again won't help
                }
                if (attempt < MaxAttempts)
                    await Task.Delay(DelayBetweenAttempts);
            }
        }

        return new ApiResult<T> { Unreachable = true, Error = ConnectionMessages.Unreachable(address.Name, address.Current, lastError, searched) };
    }
}