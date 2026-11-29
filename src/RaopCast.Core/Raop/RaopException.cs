namespace RaopCast.Core.Raop;

/// <summary>
/// The receiver never answered SETUP and none of its clock-sync (timing) requests reached this PC:
/// almost always Windows Firewall blocking inbound UDP for this program.
/// </summary>
public sealed class FirewallBlockedException() : TimeoutException(
    "The speaker did not answer SETUP and its timing requests never reached this PC. Windows Firewall is most " +
    "likely blocking incoming UDP for this program: click 'Allow' in the Windows Security prompt (or add an inbound " +
    "rule for this .exe). If your network profile is 'Public', allow Public networks or switch the network to 'Private'.");

/// <summary>An RTSP request was rejected by the receiver, with a human-readable explanation.</summary>
public sealed class RaopException(string step, int statusCode, string reason)
    : Exception($"{step} failed: RTSP {statusCode} {reason}. {Explain(statusCode)}")
{
    public string Step { get; } = step;
    public int StatusCode { get; } = statusCode;

    /// <summary>Explains RTSP status codes as AirPlay receivers use them.</summary>
    public static string Explain(int statusCode) => statusCode switch
    {
        400 => "Bad Request: the receiver could not parse the request (malformed headers or SDP).",
        401 => "Unauthorized: the speaker is protected by a password.",
        403 => "Forbidden: the receiver refuses this sender. On HomePod check Home app > Home Settings > " +
               "Speakers & TV > 'Allow Speaker & TV Access' (set to 'Everyone' or 'Anyone on the Same Network'); " +
               "the device may also require authentication (try --auth-setup).",
        404 => "Not Found: the receiver does not know this URI or endpoint.",
        406 => "Not Acceptable: the requested transport or format is not accepted.",
        415 => "Unsupported Media Type: the receiver does not accept this audio codec (try --codec alac).",
        453 => "Not Enough Bandwidth: the receiver is busy, usually because another device is already " +
               "streaming to it or a previous session was not closed. Stop the other source or wait ~30 s.",
        454 => "Session Not Found: the session expired or was closed by the receiver.",
        455 => "Method Not Valid in This State: requests were sent in an unexpected order.",
        456 => "Header Field Not Valid: a header (often Transport) was rejected.",
        461 => "Unsupported Transport: the receiver does not accept UDP/RTP transport as requested.",
        470 => "Connection Authorization Required: the receiver requires pairing (HomeKit or PIN) before streaming.",
        500 => "Internal Server Error on the receiver.",
        501 => "Not Implemented: the receiver does not support this method.",
        503 => "Service Unavailable: the receiver is temporarily unavailable.",
        _ => "Unexpected status code.",
    };
}
