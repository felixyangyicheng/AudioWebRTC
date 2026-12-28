using WowzaSample.Models;

namespace WowzaSample.Hubs;

/// <summary>
/// Strongly-typed client contract for <c>WebRTCHub</c> (Hub&lt;IWebRTCHub&gt;).
/// Method names are camelCase to match the names the browser-side
/// <c>signalingBridge.js</c> subscribes to via <c>connection.on(...)</c>.
/// </summary>
public interface IWebRTCHub
{
    /// <summary>Authoritative FULL lobby snapshot — sent to the joiner alone,
    /// right after Join. Routine changes travel as the deltas below (D1).</summary>
    Task updateUserList(List<User> users);

    // ── Delta broadcast (D1): only changes go over the wire; updateUserList
    // is reserved for full-sync (sent to each caller right after Join).

    /// <summary>A user joined the lobby.</summary>
    Task userJoined(User user);

    /// <summary>A user left the lobby.</summary>
    Task userLeft(string connectionId);

    /// <summary>A user's busy state flipped.</summary>
    Task userBusy(string connectionId, bool inCall);

    /// <summary>Sent to the callee when someone dials them.</summary>
    Task incomingCall(User caller);

    // M1 (mesh): dialing a busy user joins their call instead of being declined.

    /// <summary>Sent to each existing member when a new participant joins the call.</summary>
    Task callJoined(User joiner);

    /// <summary>Sent to a joiner with the members they must set up peers with.</summary>
    Task callStarted(List<User> members);

    /// <summary>Sent to the original caller when the callee accepts.</summary>
    Task callAccepted(User user);

    /// <summary>Sent to the caller when the call is declined or could not connect.</summary>
    Task callDeclined(User user, string reason);

    /// <summary>Sent when a call ends (hang up / peer left).</summary>
    Task callEnded(User user, string reason);

    /// <summary>Relays an SDP offer/answer or ICE candidate JSON between peers.</summary>
    Task receiveSignal(User signalingUser, string signal);

    /// <summary>#10: the server is going down for an update/restart — clients
    /// keep their reconnect backoff but get an honest reason on screen.</summary>
    Task serverShuttingDown(string reason);
}
