using System.Text.Json;
using WowzaSample.Components.Dialogs;
using WowzaSample.Models;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

public class CallSessionTests
{
    private const string MyId = "conn-me";
    private const string PeerId = "conn-peer";

    private static (CallSession Session, FakeMedia Media, FakeSignaling Signaling, List<ToastMessage> Toasts)
        CreateSession()
    {
        var media = new FakeMedia();
        var signaling = new FakeSignaling { MyConnectionId = MyId };
        var toast = new ToastService();
        var toasts = new List<ToastMessage>();
        toast.OnToastAdded += t => toasts.Add(t);
        var session = new CallSession(media, signaling, toast);
        return (session, media, signaling, toasts);
    }

    private static (CallSession Session, FakeMedia Media, FakeSignaling Signaling, List<ToastMessage> Toasts)
        CreateSession(TimeSpan ringTimeout)
    {
        var media = new FakeMedia();
        var signaling = new FakeSignaling { MyConnectionId = MyId };
        var toast = new ToastService();
        var toasts = new List<ToastMessage>();
        toast.OnToastAdded += t => toasts.Add(t);
        var session = new CallSession(media, signaling, toast, ringTimeout);
        return (session, media, signaling, toasts);
    }
    private static User Peer() => new() { Username = "Bob", ConnectionId = PeerId };

    /// <summary>Extracts the payload recorded by <see cref="FakeSignaling.SendSignalAsync"/> (format signal:&lt;payload&gt;:&lt;target&gt;).</summary>
    private static string SignalPayloadOf(string call)
    {
        Assert.StartsWith("signal:", call);
        Assert.EndsWith(":" + PeerId, call);
        return call["signal:".Length..^(":" + PeerId).Length];
    }

    // ────────────────────────── Start ──────────────────────────

    [Fact]
    public async Task StartAsync_Success_ConnectsAndReportsTransportState()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            Assert.Equal(TransportState.Connected, session.Transport);
            Assert.Contains("init", media.Calls);
            Assert.Contains("getUserMedia", media.Calls);
            Assert.Contains($"start:{MyId}:alice", signaling.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Success && t.Text.Contains("Mic-A"));
        }
    }

    [Fact]
    public async Task StartAsync_GetUserMediaFails_MarksDisconnectedAndRaisesStartFailed()
    {
        var (session, media, _, toasts) = CreateSession();
        media.GetUserMediaError = "Permission denied";
        await using (session)
        {
            var startFailed = false;
            session.StartFailed += () => startFailed = true;

            await session.StartAsync("/hub", "alice");

            Assert.Equal(TransportState.Disconnected, session.Transport);
            Assert.True(startFailed);
            Assert.Contains(toasts, t => t.Type == ToastType.Error && t.Text.Contains("Permission denied"));
        }
    }

    [Fact]
    public async Task StartAsync_Retry_WiresSignalingEventsOnlyOnce()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            media.GetUserMediaError = "denied";
            await session.StartAsync("/hub", "alice");   // fails
            media.GetUserMediaError = null;
            await session.StartAsync("/hub", "alice");   // succeeds

            // One user-list push must produce exactly one UI update, not two.
            var updates = 0;
            session.Changed += () => updates++;
            await signaling.RaiseUsers([Peer()]);
            Assert.Equal(1, updates);
            Assert.Single(session.Users);
        }
    }

    // ────────────────────────── Call flow ──────────────────────────

    [Fact]
    public async Task CallAsync_WhenConnected_StartsCallingPhase()
    {
        var (session, _, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            await session.CallAsync(Peer());

            Assert.Equal(CallPhase.Calling, session.Phase);
            Assert.Equal(PeerId, session.Partner!.ConnectionId);
            Assert.Contains($"CallUser:{PeerId}", signaling.Calls);
        }
    }

    [Fact]
    public async Task CallAsync_BeforeConnection_IsIgnored()
    {
        var (session, _, signaling, _) = CreateSession();
        await using (session)
        {
            await session.CallAsync(Peer());

            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.Empty(signaling.Calls);
        }
    }

    [Fact]
    public async Task CallAsync_OnSelf_IsIgnored()
    {
        var (session, _, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(new User { Username = "me", ConnectionId = MyId });

            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.DoesNotContain(signaling.Calls, c => c.StartsWith("CallUser"));
        }
    }

    [Fact]
    public async Task AcceptIncoming_AnswersAndSendsOffer()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            User? incoming = null;
            session.IncomingCallReceived += u => incoming = u;

            await signaling.RaiseIncoming(Peer());
            Assert.Equal(PeerId, incoming!.ConnectionId);
            Assert.Contains("ringtone", media.Calls);
            Assert.Contains(media.Calls, c => c.StartsWith("title:📞"));

            await session.AcceptIncomingAsync();

            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.NotNull(session.CallStartUtc);
            Assert.Contains($"AnswerCall:True:{PeerId}", signaling.Calls);
            Assert.Contains($"peer:{PeerId}", media.Calls);
            Assert.Contains($"signal:{media.OfferJson}:{PeerId}", signaling.Calls);
            Assert.Contains($"title:{CallSession.DefaultTitle}", media.Calls);
        }
    }

    [Fact]
    public async Task DeclineIncoming_AnswersWithFalseWithoutPeerConnection()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await signaling.RaiseIncoming(Peer());

            await session.DeclineIncomingAsync();

            Assert.Contains($"AnswerCall:False:{PeerId}", signaling.Calls);
            Assert.DoesNotContain(media.Calls, c => c.StartsWith("peer:"));
            Assert.Equal(CallPhase.Idle, session.Phase);
        }
    }

    [Fact]
    public async Task OnCallAccepted_AsCaller_EntersCallAndSendsOffer()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());

            await signaling.RaiseAccepted(Peer());

            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.Contains($"peer:{PeerId}", media.Calls);
            Assert.NotNull(session.CallStartUtc);
            Assert.Contains($"signal:{media.OfferJson}:{PeerId}", signaling.Calls);
        }
    }

    [Fact]
    public async Task OnCallDeclined_ResetsToIdleWithWarningToast()
    {
        var (session, _, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());

            await signaling.RaiseDeclined(Peer(), "busy");

            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.Null(session.Partner);
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text == "busy");
        }
    }

    [Fact]
    public async Task HangUp_ClosesPeerAndSignalingAndReturnsToIdle()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.HangUpAsync();

            Assert.Contains("hangup", signaling.Calls);
            Assert.Contains("closeAll", media.Calls);
            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.Null(session.CallStartUtc);
        }
    }

    [Fact]
    public async Task OnCallEnded_ClosesEverythingAndReportsInfo()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await signaling.RaiseEnded(Peer(), "Bob has hung up.");

            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.False(session.RtcConnected);
            Assert.Contains("closeAll", media.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Info && t.Text.Contains("hung up"));
        }
    }

    // ────────────────────────── SDP / ICE relay ──────────────────────────

    [Fact]
    public async Task OnSignalReceived_Offer_SetsRemoteAndAnswers()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            var sdp = """{"sdp":{"type":"offer","sdp":"v=0-fake"},"candidate":null}""";
            await signaling.RaiseSignal(Peer(), sdp);

            var expectedRemote = """{"type":"offer","sdp":"v=0-fake"}""";
            Assert.Contains($"setRemote:{PeerId}:{expectedRemote}", media.Calls);
            Assert.Contains($"signal:{media.AnswerJson}:{PeerId}", signaling.Calls);
            Assert.True(session.RtcConnected);
        }
    }

    [Fact]
    public async Task OnSignalReceived_Candidate_IsForwardedToBridge()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            await signaling.RaiseSignal(Peer(), """{"candidate":{"candidate":"a=candidate1"}}""");
            Assert.Contains($@"ice:conn-peer:{{""candidate"":""a=candidate1""}}", media.Calls);

            await signaling.RaiseSignal(Peer(), """{"candidate":null}""");
            Assert.Contains($"ice:{PeerId}:<null>", media.Calls);
        }
    }

    [Fact]
    public async Task IceCandidateFromBridge_RelayedAsStructuredJson()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            await media.RaiseIce(PeerId, """{"candidate":"a=x","sdpMid":"0"}""");
            var sent = signaling.Calls.Last(c => c.StartsWith("signal:"));
            using var doc = JsonDocument.Parse(SignalPayloadOf(sent));
            Assert.Equal("a=x", doc.RootElement.GetProperty("candidate").GetProperty("candidate").GetString());

            await media.RaiseIce(PeerId, null);
            var end = signaling.Calls.Last(c => c.StartsWith("signal:"));
            Assert.Equal("""{"candidate":null}""", SignalPayloadOf(end));
        }
    }

    // ────────────────────────── Transport resilience ──────────────────────────

    [Fact]
    public async Task PeerConnectionFailed_TearsCallDown()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());
            Assert.Equal(CallPhase.InCall, session.Phase);

            await media.RaisePeerState(PeerId, "connected");
            Assert.True(session.RtcConnected);

            await media.RaisePeerState(PeerId, "failed");

            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.False(session.RtcConnected);
            Assert.Contains("hangup", signaling.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text.Contains("failed"));
        }
    }

    [Fact]
    public async Task PeerState_IgnoredWhenNotInCallWithThatPartner()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer()); // Calling, not InCall yet

            await media.RaisePeerState("some-other", "failed");
            await media.RaisePeerState(PeerId, "failed");

            Assert.Equal(CallPhase.Calling, session.Phase); // still ringing
            Assert.DoesNotContain("hangup", signaling.Calls);
        }
    }

    [Fact]
    public async Task RingTimeout_NoAnswer_AutoHangsUpAndWarns()
    {
        var (session, _, signaling, toasts) = CreateSession(TimeSpan.FromMilliseconds(30));
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            Assert.Equal(CallPhase.Calling, session.Phase);

            await Task.Delay(200); // ring timeout fires

            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.Contains("hangup", signaling.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text.Contains("did not answer"));
        }
    }

    [Fact]
    public async Task RingTimeout_CancelledWhenAnswered()
    {
        var (session, _, signaling, _) = CreateSession(TimeSpan.FromMilliseconds(400));
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await Task.Delay(700); // past the ring timeout

            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.DoesNotContain("hangup", signaling.Calls);
        }
    }

    [Fact]
    public async Task OnReconnected_RejoinsHubAndRestoresConnected()
    {
        var (session, _, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            await signaling.RaiseReconnecting();
            Assert.Equal(TransportState.Reconnecting, session.Transport);

            signaling.MyConnectionId = "conn-new";
            await signaling.RaiseReconnected("conn-new");

            Assert.Equal(TransportState.Connected, session.Transport);
            Assert.Equal("conn-new", session.MyConnectionId);
            Assert.Contains("rejoin", signaling.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Success && t.Text.Contains("Reconnected"));
        }
    }

    [Fact]
    public async Task OnDisconnected_MarksIdleAndDisconnectedTransport()
    {
        var (session, _, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            await signaling.RaiseDisconnected("closed");

            Assert.Equal(TransportState.Disconnected, session.Transport);
            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.Contains(toasts, t => t.Type == ToastType.Error);
        }
    }

    // ────────────────────────── Test doubles ──────────────────────────

    private sealed class FakeMedia : IMediaBridge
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

    private sealed class FakeSignaling : ISignaling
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
}
