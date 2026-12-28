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
    public event Func<string, string, Task>? OnLocalDescription;
    public event Func<string, string, Task>? OnChat;
    public event Action<string>? OnHotkey;
    public event Action<string, bool>? OnChatCrypto;

    public void RaiseHotkey(string key) => OnHotkey?.Invoke(key);
    public void RaiseChatCrypto(string partnerId, bool engaged) => OnChatCrypto?.Invoke(partnerId, engaged);

    public Task InitializeAsync() { Calls.Add("init"); return Task.CompletedTask; }

    public Task<string> GetUserMediaAsync()
    {
        if (GetUserMediaError is not null) throw new InvalidOperationException(GetUserMediaError);
        Calls.Add("getUserMedia");
        return Task.FromResult("Mic-A");
    }

    public Task StopLocalStreamAsync() { Calls.Add("stopLocalStream"); return Task.CompletedTask; }

    public Task PlayRingtoneAsync() { Calls.Add("ringtone"); return Task.CompletedTask; }
    public Task StopRingtoneAsync() { Calls.Add("stopRingtone"); return Task.CompletedTask; }
    public Task CreatePeerConnectionAsync(string partnerId, bool polite) { Calls.Add($"peer:{partnerId}:{polite}"); return Task.CompletedTask; }
    public Task SetRemoteDescriptionAsync(string partnerId, string sdpJson) { Calls.Add($"setRemote:{partnerId}:{sdpJson}"); return Task.CompletedTask; }
    public Task AddIceCandidateAsync(string partnerId, string? candidateJson) { Calls.Add($"ice:{partnerId}:{candidateJson ?? "<null>"}"); return Task.CompletedTask; }
    public Task CloseConnectionAsync(string partnerId) { Calls.Add($"close:{partnerId}"); return Task.CompletedTask; }
    public Task CloseAllConnectionsAsync() { Calls.Add("closeAll"); return Task.CompletedTask; }
    public Task<bool> ToggleMuteAsync() { Calls.Add("mute"); return Task.FromResult(true); }
    public Task SetTitleAsync(string title) { Calls.Add($"title:{title}"); return Task.CompletedTask; }

    // N6/C15/#11: canned quality payload (report: per-leg entries + mic meter)
    public string? StatsJson { get; set; } =
        """{"mic":0.42,"entries":[{"partnerId":"conn-peer","rttMs":42,"lossPct":1.5,"kbps":30,"jitterMs":3,"level":0.31}]}""";
    public Task<string?> GetPeerStatsAllJsonAsync(string partnerIdsJson)
    {
        Calls.Add($"stats:{partnerIdsJson}");
        return Task.FromResult(StatsJson);
    }

    // N10: screen-share doubles
    public bool ShareAllowed { get; set; } = true;
    public Task<bool> StartShareAsync() { if (!ShareAllowed) return Task.FromResult(false); Calls.Add("share:start"); return Task.FromResult(true); }
    public Task StopShareAsync() { Calls.Add("share:stop"); return Task.CompletedTask; }

    public Task RaiseChat(string partnerId, string text)
        => OnChat?.Invoke(partnerId, text) ?? Task.CompletedTask;

    public Task<bool> SendChatAsync(string partnerId, string text)
    {
        Calls.Add($"chat:{partnerId}:{text}");
        return Task.FromResult(ChatOpens);
    }

    public Task<bool> SendTypingAsync(string partnerId)
    {
        Calls.Add($"typing:{partnerId}");
        return Task.FromResult(ChatOpens);
    }

    /// <summary>false = channel exists but is neither open nor queueable (A5).</summary>
    public bool ChatOpens { get; set; } = true;

    public Task RaiseIce(string partnerId, string? json)
        => OnIceCandidate?.Invoke(partnerId, json) ?? Task.CompletedTask;

    public Task RaisePeerState(string partnerId, string state)
        => OnPeerState?.Invoke(partnerId, state) ?? Task.CompletedTask;

    // W1: Wowza WHIP doubles
    public bool WhipConfigured { get; set; } = true;
    public string? WhipError { get; set; }

    public Task<bool> WhipPublishAsync()
    {
        if (WhipError is not null) throw new InvalidOperationException(WhipError);
        if (!WhipConfigured) throw new InvalidOperationException("Wowza ingest URL not configured (Wowza:IngestUrl)");
        Calls.Add("whip:publish");
        return Task.FromResult(true);
    }

    public Task WhipStopAsync() { Calls.Add("whip:stop"); return Task.CompletedTask; }

    public event Action? OnWhipStopped;
    public void RaiseWhipStopped() => OnWhipStopped?.Invoke();

    public Task RaiseLocalDescription(string partnerId, string descriptionJson)
        => OnLocalDescription?.Invoke(partnerId, descriptionJson) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() { Calls.Add("dispose-media"); return ValueTask.CompletedTask; }
}

internal sealed class FakeSignaling : ISignaling
{
    public List<string> Calls { get; } = [];

    public string? MyConnectionId { get; set; }
    public string? MyUsername { get; set; }

    public event Func<List<User>, Task>? OnUserListUpdated;
    public event Func<User, Task>? OnUserJoined;
    public event Func<string, Task>? OnUserLeft;
    public event Func<string, bool, Task>? OnUserBusy;
    public event Func<User, Task>? OnIncomingCall;
    public event Func<List<User>, Task>? OnCallStarted;
    public event Func<User, Task>? OnCallJoined;
    public event Func<User, string, Task>? OnCallDeclined;
    public event Func<User, Task>? OnCallAccepted;
    public event Func<User, string, Task>? OnCallEnded;
    public event Func<User, string, Task>? OnSignalReceived;
    public event Func<string, Task>? OnReconnecting;
    public event Func<string, Task>? OnReconnected;
    public event Func<string, Task>? OnDisconnected;
    public event Func<string, Task>? OnServerShutdown;

    public Task StartAsync(string hubUrl, string username, string room = "Main")
    {
        Calls.Add($"start:{MyConnectionId}:{username}:{room}");
        return Task.CompletedTask;
    }

    public Task CallUserAsync(string targetConnectionId) { Calls.Add($"CallUser:{targetConnectionId}"); return Task.CompletedTask; }
    public Task AnswerCallAsync(bool accept, string callerConnectionId) { Calls.Add($"AnswerCall:{accept}:{callerConnectionId}"); return Task.CompletedTask; }
    public Task HangUpAsync(string? qualityJson = null)
    {
        Calls.Add("hangup");
        LastHangUpQuality = qualityJson; // #13
        return Task.CompletedTask;
    }

    public string? LastHangUpQuality { get; set; }
    public Task RejoinAsync() { Calls.Add("rejoin"); return Task.CompletedTask; }
    public Task LeaveAsync() { Calls.Add("leave"); return Task.CompletedTask; }
    public Task SendSignalAsync(string signal, string targetConnectionId) { Calls.Add($"signal:{signal}:{targetConnectionId}"); return Task.CompletedTask; }

    // CDR: canned recent-calls response.
    public List<WowzaSample.Models.CallSummary> RecentCallsResult { get; set; } = [];
    public Task<List<WowzaSample.Models.CallSummary>> GetRecentCallsAsync()
        => Task.FromResult(RecentCallsResult);

    public Task RaiseUsers(List<User> users) => OnUserListUpdated?.Invoke(users) ?? Task.CompletedTask;
    public Task RaiseUserJoined(User user) => OnUserJoined?.Invoke(user) ?? Task.CompletedTask;
    public Task RaiseUserLeft(string connectionId) => OnUserLeft?.Invoke(connectionId) ?? Task.CompletedTask;
    public Task RaiseUserBusy(string connectionId, bool inCall) => OnUserBusy?.Invoke(connectionId, inCall) ?? Task.CompletedTask;
    public Task RaiseIncoming(User user) => OnIncomingCall?.Invoke(user) ?? Task.CompletedTask;
    public Task RaiseCallStarted(List<User> members) => OnCallStarted?.Invoke(members) ?? Task.CompletedTask;
    public Task RaiseCallJoined(User joiner) => OnCallJoined?.Invoke(joiner) ?? Task.CompletedTask;
    public Task RaiseAccepted(User user) => OnCallAccepted?.Invoke(user) ?? Task.CompletedTask;
    public Task RaiseDeclined(User user, string reason) => OnCallDeclined?.Invoke(user, reason) ?? Task.CompletedTask;
    public Task RaiseEnded(User user, string reason) => OnCallEnded?.Invoke(user, reason) ?? Task.CompletedTask;
    public Task RaiseSignal(User user, string signal) => OnSignalReceived?.Invoke(user, signal) ?? Task.CompletedTask;
    public Task RaiseReconnecting() => OnReconnecting?.Invoke("") ?? Task.CompletedTask;
    public Task RaiseReconnected(string connectionId) => OnReconnected?.Invoke(connectionId) ?? Task.CompletedTask;
    public Task RaiseDisconnected(string error) => OnDisconnected?.Invoke(error) ?? Task.CompletedTask;
    public Task RaiseServerShutdown(string reason) => OnServerShutdown?.Invoke(reason) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() { Calls.Add("dispose-signal"); return ValueTask.CompletedTask; }
}
