using WowzaSample.Models;
using WowzaSample.Services;

namespace WowzaSample.Tests.Services;

// T7: shared test doubles for the signaling + media contracts, previously
// nested in CallSessionTests, now reusable by component tests.

internal sealed class FakeMedia : IMediaBridge
{
    public List<string> Calls { get; } = [];
    public string? GetUserMediaError { get; set; }
    public string OfferJson { get; } = """{"type":"offer","sdp":"v=0-offer"}""";
    public string AnswerJson { get; } = """{"type":"answer","sdp":"v=0-answer"}""";

    public event Func<string, string?, Task>? OnIceCandidate;
    public event Func<string, string, Task>? OnPeerState;

    public Task InitializeAsync() { Calls.Add("init"); return Task.CompletedTask; }

    public Task<string> GetUserMediaAsync()
    {
        if (GetUserMediaError is not null) throw new InvalidOperationException(GetUserMediaError);
        Calls.Add("getUserMedia");
        return Task.FromResult("Mic-A");
    }

    public Task PlayRingtoneAsync() { Calls.Add("ringtone"); return Task.CompletedTask; }
    public Task StopRingtoneAsync() { Calls.Add("stopRingtone"); return Task.CompletedTask; }
    public Task CreatePeerConnectionAsync(string partnerId) { Calls.Add($"peer:{partnerId}"); return Task.CompletedTask; }
    public Task<string> CreateOfferAsync(string partnerId) { Calls.Add($"offer:{partnerId}"); return Task.FromResult(OfferJson); }
    public Task<string> CreateAnswerAsync(string partnerId) { Calls.Add($"answer:{partnerId}"); return Task.FromResult(AnswerJson); }
    public Task SetRemoteDescriptionAsync(string partnerId, string sdpJson) { Calls.Add($"setRemote:{partnerId}:{sdpJson}"); return Task.CompletedTask; }
    public Task AddIceCandidateAsync(string partnerId, string? candidateJson) { Calls.Add($"ice:{partnerId}:{candidateJson ?? "<null>"}"); return Task.CompletedTask; }
    public Task CloseAllConnectionsAsync() { Calls.Add("closeAll"); return Task.CompletedTask; }
    public Task<bool> ToggleMuteAsync() { Calls.Add("mute"); return Task.FromResult(true); }
    public Task SetTitleAsync(string title) { Calls.Add($"title:{title}"); return Task.CompletedTask; }

    public Task RaiseIce(string partnerId, string? json)
        => OnIceCandidate?.Invoke(partnerId, json) ?? Task.CompletedTask;

    public Task RaisePeerState(string partnerId, string state)
        => OnPeerState?.Invoke(partnerId, state) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() { Calls.Add("dispose-media"); return ValueTask.CompletedTask; }
}

internal sealed class FakeSignaling : ISignaling
{
    public List<string> Calls { get; } = [];

    public string? MyConnectionId { get; set; }
    public string? MyUsername { get; set; }

    public event Func<List<User>, Task>? OnUserListUpdated;
    public event Func<User, Task>? OnIncomingCall;
    public event Func<User, string, Task>? OnCallDeclined;
    public event Func<User, Task>? OnCallAccepted;
    public event Func<User, string, Task>? OnCallEnded;
    public event Func<User, string, Task>? OnSignalReceived;
    public event Func<string, Task>? OnReconnecting;
    public event Func<string, Task>? OnReconnected;
    public event Func<string, Task>? OnDisconnected;

    public Task StartAsync(string hubUrl, string username)
    {
        Calls.Add($"start:{MyConnectionId}:{username}");
        return Task.CompletedTask;
    }

    public Task CallUserAsync(string targetConnectionId) { Calls.Add($"CallUser:{targetConnectionId}"); return Task.CompletedTask; }
    public Task AnswerCallAsync(bool accept, string callerConnectionId) { Calls.Add($"AnswerCall:{accept}:{callerConnectionId}"); return Task.CompletedTask; }
    public Task HangUpAsync() { Calls.Add("hangup"); return Task.CompletedTask; }
    public Task RejoinAsync() { Calls.Add("rejoin"); return Task.CompletedTask; }
    public Task SendSignalAsync(string signal, string targetConnectionId) { Calls.Add($"signal:{signal}:{targetConnectionId}"); return Task.CompletedTask; }

    public Task RaiseUsers(List<User> users) => OnUserListUpdated?.Invoke(users) ?? Task.CompletedTask;
    public Task RaiseIncoming(User user) => OnIncomingCall?.Invoke(user) ?? Task.CompletedTask;
    public Task RaiseAccepted(User user) => OnCallAccepted?.Invoke(user) ?? Task.CompletedTask;
    public Task RaiseDeclined(User user, string reason) => OnCallDeclined?.Invoke(user, reason) ?? Task.CompletedTask;
    public Task RaiseEnded(User user, string reason) => OnCallEnded?.Invoke(user, reason) ?? Task.CompletedTask;
    public Task RaiseSignal(User user, string signal) => OnSignalReceived?.Invoke(user, signal) ?? Task.CompletedTask;
    public Task RaiseReconnecting() => OnReconnecting?.Invoke("") ?? Task.CompletedTask;
    public Task RaiseReconnected(string connectionId) => OnReconnected?.Invoke(connectionId) ?? Task.CompletedTask;
    public Task RaiseDisconnected(string error) => OnDisconnected?.Invoke(error) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() { Calls.Add("dispose-signal"); return ValueTask.CompletedTask; }
}
