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
    event Func<User, Task>? OnIncomingCall;
    event Func<User, string, Task>? OnCallDeclined;
    event Func<User, Task>? OnCallAccepted;
    event Func<User, string, Task>? OnCallEnded;
    event Func<User, string, Task>? OnSignalReceived;
    event Func<string, Task>? OnReconnecting;
    event Func<string, Task>? OnReconnected;
    event Func<string, Task>? OnDisconnected;

    Task StartAsync(string hubUrl, string username);
    Task CallUserAsync(string targetConnectionId);
    Task AnswerCallAsync(bool accept, string callerConnectionId);
    Task HangUpAsync();
    Task RejoinAsync();
    Task SendSignalAsync(string signal, string targetConnectionId);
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

    Task InitializeAsync();
    Task<string> GetUserMediaAsync();
    Task PlayRingtoneAsync();
    Task StopRingtoneAsync();
    Task CreatePeerConnectionAsync(string partnerId);
    Task<string> CreateOfferAsync(string partnerId);
    Task<string> CreateAnswerAsync(string partnerId);
    Task SetRemoteDescriptionAsync(string partnerId, string sdpJson);
    Task AddIceCandidateAsync(string partnerId, string? candidateJson);
    Task CloseAllConnectionsAsync();
    Task<bool> ToggleMuteAsync();

    /// <summary>Set the browser tab title (used for incoming-call flashing).</summary>
    Task SetTitleAsync(string title);
}
