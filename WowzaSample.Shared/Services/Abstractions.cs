using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Abstraction over the browser-side SignalR bridge (implemented by <see cref="SignalingService"/>).
/// Lets <see cref="CallSession"/> be unit-tested without JS interop.
/// </summary>
public interface ISignaling : IAsyncDisposable
{
    string? MyConnectionId { get; }
    string? MyUsername { get; }

    event Func<List<User>, Task>? OnUserListUpdated;
    // D1: lobby deltas (upsert / remove / busy-flag flip), applied incrementally.
    event Func<User, Task>? OnUserJoined;
    event Func<string, Task>? OnUserLeft;
    event Func<string, bool, Task>? OnUserBusy;
    event Func<User, Task>? OnIncomingCall;
    // M1/M2 mesh: callStarted → we joined (list of members to peer with);
    // callJoined → someone joined OUR call (set up a polite peer for them).
    event Func<List<User>, Task>? OnCallStarted;
    event Func<User, Task>? OnCallJoined;
    event Func<User, string, Task>? OnCallDeclined;
    event Func<User, Task>? OnCallAccepted;
    event Func<User, string, Task>? OnCallEnded;
    event Func<User, string, Task>? OnSignalReceived;
    event Func<string, Task>? OnReconnecting;
    event Func<string, Task>? OnReconnected;
    event Func<string, Task>? OnDisconnected;
    /// <summary>#10: server announced a graceful shutdown (reason text).</summary>
    event Func<string, Task>? OnServerShutdown;

    /// <summary>N9: join a named lobby room (default Main).</summary>
    Task StartAsync(string hubUrl, string username, string room = "Main");
    Task CallUserAsync(string targetConnectionId);
    Task AnswerCallAsync(bool accept, string callerConnectionId);
    /// <summary>#13: optional media-quality summary (JSON) recorded in the CDR.</summary>
    Task HangUpAsync(string? qualityJson = null);
    Task RejoinAsync();
    /// <summary>E26: graceful lobby exit (stop the browser SignalR connection;
    /// a later StartAsync reconnects cleanly).</summary>
    Task LeaveAsync();
    Task SendSignalAsync(string signal, string targetConnectionId);

    /// <summary>CDR: recent completed calls for the lobby panel.</summary>
    Task<List<CallSummary>> GetRecentCallsAsync();
}

/// <summary>
/// Abstraction over the browser WebRTC APIs (implemented by <see cref="WebRTCService"/>).
/// </summary>
public interface IMediaBridge : IAsyncDisposable
{
    event Func<string, string?, Task>? OnIceCandidate;

    /// <summary>Raised when a peer connection changes state (R2):
    /// "new|connecting|connected|disconnected|failed|closed".</summary>
    event Func<string, string, Task>? OnPeerState;

    /// <summary>T1: perfect negotiation — the bridge produces SDP offers/answers
    /// itself (onnegotiationneeded) and hands them to .NET for hub relay.</summary>
    event Func<string, string, Task>? OnLocalDescription;

    /// <summary>#15: global call shortcut pressed ("m"/"h"), reported by the
    /// bridge's document-level keydown listener (never fires inside inputs).</summary>
    event Action<string>? OnHotkey;

    Task InitializeAsync();
    Task<string> GetUserMediaAsync();

    /// <summary>Stop and release the local media stream (mic free / re-acquire flow).</summary>
    Task StopLocalStreamAsync();

    Task PlayRingtoneAsync();
    Task StopRingtoneAsync();
    /// <param name="polite">Perfect-negotiation role: answering side polite=true, caller false.</param>
    Task CreatePeerConnectionAsync(string partnerId, bool polite);
    Task SetRemoteDescriptionAsync(string partnerId, string sdpJson);
    Task AddIceCandidateAsync(string partnerId, string? candidateJson);
    /// <summary>M2: close one mesh leg without touching the others.</summary>
    Task CloseConnectionAsync(string partnerId);
    Task CloseAllConnectionsAsync();
    Task<bool> ToggleMuteAsync();

    // ── C1: DataChannel chat (P2P, bypasses the hub) ──

    /// <summary>Raised when a chat line arrives from a partner.</summary>
    event Func<string, string, Task>? OnChat;

    /// <summary>Send one chat line to a partner; false when the channel is not open.</summary>
    Task<bool> SendChatAsync(string partnerId, string text);

    /// <summary>#12: fire-and-forget typing hint (control frame on the chat
    /// channel); false when the channel is not open.</summary>
    Task<bool> SendTypingAsync(string partnerId);

    /// <summary>R4 E2EE: per-leg encryption engaged/released (bridge-side
    /// ECDH+AES-GCM handshake over the DataChannel itself).</summary>
    event Action<string, bool>? OnChatCrypto;

    /// <summary>Set the browser tab title (used for incoming-call flashing).</summary>
    Task SetTitleAsync(string title);

    // ── W1: Wowza WHIP ingest ──

    /// <summary>Publish the local mic stream to the configured Wowza ingest URL.
    /// Throws when unconfigured or the WHIP POST fails.</summary>
    Task<bool> WhipPublishAsync();

    Task WhipStopAsync();

    /// <summary>Raised when the bridge reports a live WHIP publish has died
    /// (ICE failure / ingest closed) so the session UI can resync.</summary>
    event Action? OnWhipStopped;

    // N6/C15: whole-conference quality in ONE interop hop; returns the
    // bridge's stats-array JSON ([{partnerId,…}]) or null.
    Task<string?> GetPeerStatsAllJsonAsync(string partnerIdsJson);

    // ── N10: screen sharing ──

    /// <summary>Start getDisplayMedia sharing across all live legs; false when denied.</summary>
    Task<bool> StartShareAsync();

    Task StopShareAsync();
}
