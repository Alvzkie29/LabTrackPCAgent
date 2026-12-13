using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;

namespace LabTrackAgent.Services;

/// <summary>
/// Turns a failed connection into a sentence a student can act on, followed by what the lab staff
/// should check. Students only need the first part ("tell the laboratory assistant"); the part in
/// brackets tells staff which computer and which problem.
/// </summary>
public static class ConnectionMessages
{
    public static string Unreachable(string what, Uri address, Exception? error, bool searched = false)
    {
        var host = address.Host;
        var detail = error switch
        {
            _ when NameNotFound(error) =>
                $"This PC can't find the computer named \"{host}\". Check that this PC is on the same Wi-Fi or network as the {what}.",
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                or HttpRequestException { InnerException: AuthenticationException } =>
                $"This PC doesn't trust the {what} at {host}. Its address or security certificate changed, so LabTrack Setup must be run again on this PC with a new student PC file.",
            TaskCanceledException =>
                $"The {what} at {host} took too long to answer. The network may be slow, or the {what} is busy.",
            _ when searched =>
                $"The {what} at {host} is not answering, and this PC could not find it anywhere else on this network. "
                + $"Check that the {what} is turned on and connected to the same Wi-Fi or network as this PC.",
            _ =>
                $"The {what} at {host} is not answering. Check that it is turned on and on the same Wi-Fi or network as this PC.",
        };
        return $"Can't connect to the LabTrack {what}. Please tell the laboratory assistant.\n({detail})";
    }

    private static bool NameNotFound(Exception? error)
    {
        if (error is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }) return true;
        for (var e = error; e is not null; e = e.InnerException)
            if (e is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain })
                return true;
        return false;
    }

    /// <summary>Neither the Server nor the Master PC could be reached: one sentence, then what failed for each.</summary>
    public static string Both(string? serverError, string? masterError)
    {
        static string Detail(string? message) =>
            message is not null && message.IndexOf('\n') is var i and >= 0 ? message[(i + 1)..] : "";
        var details = string.Join("\n", new[] { Detail(serverError), Detail(masterError) }.Where(d => d.Length > 0));
        return "Can't connect to the LabTrack Server or the Master PC. Please tell the laboratory assistant."
            + (details.Length > 0 ? "\n" + details : "");
    }

    /// <summary>For an answer from the server that carried no message of its own.</summary>
    public static string ForStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => "Your login expired. Please log in again.",
        HttpStatusCode.Forbidden => "Only student accounts can log in on lab computers.",
        HttpStatusCode.NotFound => "The LabTrack Server didn't recognise this request. This PC and the Server may be on different versions of LabTrack. Please tell the laboratory assistant.",
        HttpStatusCode.TooManyRequests => "Too many attempts. Please wait a minute and try again.",
        >= HttpStatusCode.InternalServerError => "The LabTrack Server had a problem and could not finish this. Please try again in a moment. If it keeps happening, tell the laboratory assistant.",
        _ => "The LabTrack Server could not accept this request. Please try again, or tell the laboratory assistant.",
    };
}
