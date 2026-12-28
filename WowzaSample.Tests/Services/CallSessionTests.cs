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
            Assert.Contains(signaling.Calls, c => c.StartsWith($"start:{MyId}:alice:Main")); // N9 default room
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

    [Fact]
    public async Task DeltaUpdates_AreAppliedIncrementallyAndIdempotently()
    {
        var (session, _, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            await signaling.RaiseUsers([new User { Username = "me", ConnectionId = MyId }]);
            await signaling.RaiseUserJoined(Peer());
            await signaling.RaiseUserJoined(Peer());   // duplicate join = upsert, no double entry
            Assert.Equal(2, session.Users.Count);

            await signaling.RaiseUserBusy(PeerId, true);
            Assert.True(session.Users.Single(u => u.ConnectionId == PeerId).InCall);

            await signaling.RaiseUserLeft(PeerId);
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
    public async Task AcceptIncoming_AnswersAndCreatesPolitePeer()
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
            Assert.Contains($"peer:{PeerId}:True", media.Calls); // answering side = polite (T1)
            Assert.Contains($"title:{CallSession.DefaultTitle}", media.Calls);

            // T1: descriptions produced by the bridge's negotiation are relayed verbatim.
            await media.RaiseLocalDescription(PeerId, """{"type":"answer","sdp":"v=0-x"}""");
            Assert.Contains("""signal:{"type":"answer","sdp":"v=0-x"}:conn-peer""", signaling.Calls);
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
    public async Task SecondIncomingWhileRinging_AutoDeclinesTheFirst()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            var carl = new User { Username = "Carl", ConnectionId = "conn-carl" };
            await signaling.RaiseIncoming(Peer()); // Bob rings
            await signaling.RaiseIncoming(carl);   // Carl rings while Bob is pending

            // Bob gets politely auto-declined instead of ringing an orphaned offer.
            Assert.Contains($"AnswerCall:False:{PeerId}", signaling.Calls);

            await session.AcceptIncomingAsync();
            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.Contains(carl.ConnectionId, session.Partners.Select(p => p.ConnectionId));
            Assert.Contains($"peer:{carl.ConnectionId}:True", media.Calls); // polite vs Carl
        }
    }

    [Fact]
    public async Task IncomingWhileInCall_DeclinedWithoutStealingTheDialog()
    {
        var (session, _, signaling, _) = CreateSession();
        var dialogs = 0;
        session.IncomingCallReceived += _ => dialogs++;
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer()); // InCall with Bob

            var carl = new User { Username = "Carl", ConnectionId = "conn-carl" };
            await signaling.RaiseIncoming(carl);

            Assert.Contains($"AnswerCall:False:{carl.ConnectionId}", signaling.Calls);
            Assert.Equal(0, dialogs); // dialog never popped
            Assert.Single(session.Partners); // Bob untouched
        }
    }

    [Fact]
    public async Task EnteringCallWhilePendingIncoming_ReleasesThePendingOne()
    {
        var (session, _, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            var carl = new User { Username = "Carl", ConnectionId = "conn-carl" };
            await signaling.RaiseIncoming(carl); // Carl rings while our dial is out
            await session.CallAsync(Peer());

            await signaling.RaiseAccepted(Peer());

            Assert.Contains($"AnswerCall:False:{carl.ConnectionId}", signaling.Calls);
            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.Contains(PeerId, session.Partners.Select(p => p.ConnectionId));
        }
    }

    [Fact]
    public async Task OnCallAccepted_AsCaller_EntersCallAndCreatesImpolitePeer()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());

            await signaling.RaiseAccepted(Peer());

            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.Contains($"peer:{PeerId}:False", media.Calls); // dialing side = impolite (T1)
            Assert.NotNull(session.CallStartUtc);

            // Our negotiated offer is relayed over the hub.
            await media.RaiseLocalDescription(PeerId, media.OfferJson);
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

            // Wire format = the RTCSessionDescription JSON itself (T1 fix).
            var offer = """{"type":"offer","sdp":"v=0-fake"}""";
            await signaling.RaiseSignal(Peer(), offer);

            Assert.Contains($"setRemote:{PeerId}:{offer}", media.Calls);
            // T1: .NET no longer answers explicitly; the bridge's
            // onnegotiationneeded raises OnLocalDescription which gets relayed.
            Assert.DoesNotContain($"signal:{media.AnswerJson}:{PeerId}", signaling.Calls);
            Assert.True(session.RtcConnected);
        }
    }

    [Fact]
    public async Task OnSignalReceived_Answer_SetsRemoteWithoutAnsweringBack()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            var answer = """{"type":"answer","sdp":"v=0-fake"}""";
            await signaling.RaiseSignal(Peer(), answer);

            Assert.Contains($"setRemote:{PeerId}:{answer}", media.Calls);
            Assert.DoesNotContain(signaling.Calls, c => c.StartsWith($"signal:{media.AnswerJson}"));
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

    // ────────────────────────── M2 mesh: multi-partner ──────────────────────────

    [Fact]
    public async Task CallStarted_AsJoiner_CreatesImpolitePeersWithEveryMember()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer()); // dial busy Bob → hub joins the call

            await signaling.RaiseCallStarted([Peer(), new User { Username = "Carol", ConnectionId = "conn-charlie" }]);

            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.Equal(2, session.Partners.Count);
            Assert.Contains($"peer:{PeerId}:False", media.Calls);
            Assert.Contains("peer:conn-charlie:False", media.Calls);
            Assert.NotNull(session.CallStartUtc);
        }
    }

    [Fact]
    public async Task CallJoined_AsMember_AddsPolitePeerForJoiner()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer()); // alice-bob live

            await signaling.RaiseCallJoined(new User { Username = "Carol", ConnectionId = "conn-charlie" });

            Assert.Contains("peer:conn-charlie:True", media.Calls); // joiner offers → we are polite
            Assert.Equal(2, session.Partners.Count);
            Assert.Equal(CallPhase.InCall, session.Phase);
        }
    }

    [Fact]
    public async Task CallEnded_InMeshCall_DropsOnlyThatPeer()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseCallStarted([Peer(), new User { Username = "Carol", ConnectionId = "conn-charlie" }]);

            await signaling.RaiseEnded(Peer(), "Bob has hung up.");

            Assert.Equal(CallPhase.InCall, session.Phase);     // still with Carol
            Assert.Single(session.Partners);
            Assert.Equal("conn-charlie", session.Partners[0].ConnectionId);
            Assert.Contains("close:conn-peer", media.Calls);    // only Bob's leg closed
            Assert.DoesNotContain("closeAll", media.Calls);
            Assert.Contains(toasts, t => t.Text.Contains("Bob has hung up"));
        }
    }

    [Fact]
    public async Task PeerLost_InMeshCall_DropsOnlyThatPeer()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseCallStarted([Peer(), new User { Username = "Carol", ConnectionId = "conn-charlie" }]);

            await media.RaisePeerState(PeerId, "failed");

            Assert.Equal(CallPhase.InCall, session.Phase);
            Assert.Single(session.Partners);
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text.Contains("Lost Bob"));
            Assert.DoesNotContain("hangup", signaling.Calls);
        }
    }

    // ────────────────────────── C1: DataChannel chat ──────────────────────────

    [Fact]
    public async Task SendChat_BroadcastsToAllPartnersAndEchoesLocally()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseCallStarted(
            [
                Peer(),
                new User { Username = "Carol", ConnectionId = "conn-charlie" },
            ]);

            await session.SendChatAsync("hello mesh");

            Assert.Contains($"chat:{PeerId}:hello mesh", media.Calls);
            Assert.Contains("chat:conn-charlie:hello mesh", media.Calls);
            Assert.Single(session.Chat);
            Assert.Equal("hello mesh", session.Chat[0].Text);
            Assert.DoesNotContain("signal:hello", signaling.Calls); // never via the hub
        }
    }

    [Fact]
    public async Task ReceiveChat_LandsInTheTranscriptWithSenderName()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await media.RaiseChat(PeerId, "hey alice");

            Assert.Single(session.Chat);
            Assert.Equal("Bob", session.Chat[0].SenderName);
            Assert.Equal("hey alice", session.Chat[0].Text);
        }
    }

    [Fact]
    public async Task ChatCryptoState_TracksEngagedLegs()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            media.RaiseChatCrypto(PeerId, true); // R4
            Assert.Equal(1, session.EncryptedPeerCount);

            media.RaiseChatCrypto(PeerId, true); // idempotent
            Assert.Equal(1, session.EncryptedPeerCount);

            media.RaiseChatCrypto(PeerId, false);
            Assert.Equal(0, session.EncryptedPeerCount);
        }
    }

    [Fact]
    public async Task Hotkeys_MuteTogglesAndHangUpEndsCall()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            media.RaiseHotkey("m"); // #15
            Assert.Contains("mute", media.Calls);

            media.RaiseHotkey("h");
            Assert.Contains("hangup", signaling.Calls);
            Assert.Equal(CallPhase.Idle, session.Phase);

            media.Calls.Clear();
            media.RaiseHotkey("m"); // idle: must be ignored
            Assert.DoesNotContain("mute", media.Calls);
        }
    }

    [Fact]
    public async Task TypingControlFrame_ShowsHintWithoutTouchingTranscript()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await media.RaiseChat(PeerId, "\u001Etyping"); // chat rides the media bridge

            Assert.Equal("Bob", session.TypingPartner); // #12
            Assert.Empty(session.Chat);                 // control never persists
        }
    }

    [Fact]
    public async Task NotifyTyping_IsThrottledAndFanOutPerPartner()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.NotifyTypingAsync();
            await session.NotifyTypingAsync(); // inside the 2 s window: dropped

            Assert.Single(media.Calls, c => c == $"typing:{PeerId}");
        }
    }

    [Fact]
    public async Task ChatTranscript_IsCappedAtMaxLines()
    {
        var (session, _, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            for (var i = 1; i <= 520; i++)
            {
                await session.SendChatAsync("m" + i);
            }

            Assert.Equal(500, session.Chat.Count); // A7: bounded transcript
            Assert.Equal("m520", session.Chat[^1].Text);
            Assert.Equal("m21", session.Chat[0].Text); // oldest dropped first
        }
    }

    [Fact]
    public async Task SendChat_WhenNoLegAccepts_WarnsWithoutEchoing()
    {
        var (session, media, signaling, toasts) = CreateSession();
        media.ChatOpens = false;
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.SendChatAsync("ghosted");

            Assert.Empty(session.Chat); // A5: no phantom echo for an undeliverable line
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text.Contains("No chat channel"));
        }
    }

    [Fact]
    public async Task SendChat_IgnoresEmptyOversizedAndIdle()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.SendChatAsync("while idle"); // must be ignored

            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.SendChatAsync("   ");
            await session.SendChatAsync(new string('x', 500));

            Assert.Empty(session.Chat);
            Assert.DoesNotContain(media.Calls, c => c.StartsWith("chat:"));
        }
    }

    // ────────────────────────── W1: Wowza WHIP publish ──────────────────────────

    [Fact]
    public async Task ToggleWowzaPublish_StartsThenStopsWithToasts()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.ToggleWowzaPublishAsync();
            Assert.True(session.PublishingToWowza);
            Assert.Contains("whip:publish", media.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Success && t.Text.Contains("Publishing"));

            await session.ToggleWowzaPublishAsync();
            Assert.False(session.PublishingToWowza);
            Assert.Contains("whip:stop", media.Calls);
        }
    }

    [Fact]
    public async Task ToggleWowzaPublish_Unconfigured_ReportsErrorToast()
    {
        var (session, media, signaling, toasts) = CreateSession();
        media.WhipConfigured = false;
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.ToggleWowzaPublishAsync();

            Assert.False(session.PublishingToWowza);
            Assert.Contains(toasts, t => t.Type == ToastType.Error && t.Text.Contains("not configured"));
        }
    }

    [Fact]
    public async Task WhipPublish_DiesAtBridge_SessionSyncsOffWithWarning()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.ToggleWowzaPublishAsync();
            Assert.True(session.PublishingToWowza);

            // The bridge reports the live publish died (ICE failed / ingest closed).
            media.RaiseWhipStopped();

            Assert.False(session.PublishingToWowza);
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text.Contains("Wowza"));

            // A user-initiated stop afterwards must not double-report.
            media.RaiseWhipStopped();
            Assert.Equal(1, toasts.Count(t => t.Type == ToastType.Warning && t.Text.Contains("Wowza")));
        }
    }

    // ────────────────────────── N10: screen share ──────────────────────────

    [Fact]
    public async Task ToggleShare_StartsThenStops()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.ToggleShareAsync();
            Assert.True(session.Sharing);
            Assert.Contains("share:start", media.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Success && t.Text.Contains("Sharing your screen"));

            await session.ToggleShareAsync();
            Assert.False(session.Sharing);
            Assert.Contains("share:stop", media.Calls);
        }
    }

    [Fact]
    public async Task ToggleShare_Denied_ReportsErrorAndStaysOff()
    {
        var (session, media, signaling, toasts) = CreateSession();
        media.ShareAllowed = false;
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.ToggleShareAsync();

            Assert.False(session.Sharing);
            Assert.Contains(toasts, t => t.Type == ToastType.Error && t.Text.Contains("cancelled or denied"));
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
    public async Task IncomingTimeout_NoCalleeAction_AutoDeclinesAndWarns()
    {
        var (session, _, signaling, toasts) = CreateSession(TimeSpan.FromMilliseconds(30));
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await signaling.RaiseIncoming(Peer());

            await Task.Delay(250);

            Assert.Contains($"AnswerCall:False:{PeerId}", signaling.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text.Contains("auto-declined"));
            Assert.Equal(CallPhase.Idle, session.Phase);
        }
    }

    [Fact]
    public async Task IncomingAccepted_CancelsAutoDecline()
    {
        var (session, _, signaling, _) = CreateSession(TimeSpan.FromMilliseconds(400));
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await signaling.RaiseIncoming(Peer());
            await session.AcceptIncomingAsync();

            await Task.Delay(700);

            Assert.DoesNotContain($"AnswerCall:False:{PeerId}", signaling.Calls);
            Assert.Equal(CallPhase.InCall, session.Phase);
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

    [Fact]
    public async Task OnDisconnected_ReleasesMic_AndNextDialReAcquiresIt()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            Assert.Equal(1, media.Calls.Count(c => c == "getUserMedia"));

            await signaling.RaiseDisconnected("server gone");

            // devices freed: all legs closed + local stream stopped
            Assert.Contains("closeAll", media.Calls);
            Assert.Contains("stopLocalStream", media.Calls);
            Assert.Equal(CallPhase.Idle, session.Phase);

            // back online (R4 cold-reconnect path) — the NEXT dial must re-take
            // the microphone that the disconnect released
            await signaling.RaiseReconnected(MyId);
            await session.CallAsync(Peer());

            Assert.Equal(2, media.Calls.Count(c => c == "getUserMedia")); // lazily re-acquired
            Assert.Equal(CallPhase.Calling, session.Phase);
            Assert.Contains($"CallUser:{PeerId}", signaling.Calls);
        }
    }

    [Fact]
    public async Task CallAsync_WhenMicCannotBeReacquired_StaysIdle()
    {
        var (session, media, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");
            await signaling.RaiseDisconnected("gone");
            await signaling.RaiseReconnected(MyId);
            media.GetUserMediaError = "Permission revoked";

            await session.CallAsync(Peer());

            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.DoesNotContain($"CallUser:{PeerId}", signaling.Calls);
            Assert.Contains(toasts, t => t.Type == ToastType.Error && t.Text.Contains("Microphone unavailable"));
        }
    }

    [Fact]
    public async Task OnServerShutdown_ShowsHonestUpdatingState()
    {
        var (session, _, signaling, toasts) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice");

            await signaling.RaiseServerShutdown("The server is updating — reconnecting automatically.");

            Assert.Equal(TransportState.Reconnecting, session.Transport);
            Assert.Contains(toasts, t => t.Type == ToastType.Warning && t.Text.Contains("updating"));
            Assert.Equal(CallPhase.Idle, session.Phase);
        }
    }

    [Fact]
    public async Task LeaveLobby_HangsUpReleasesMicAndAllowsRejoin()
    {
        var (session, media, signaling, _) = CreateSession();
        await using (session)
        {
            await session.StartAsync("/hub", "alice", "Lounge");
            await session.CallAsync(Peer());
            await signaling.RaiseAccepted(Peer());

            await session.LeaveLobbyAsync();

            Assert.Contains("hangup", signaling.Calls);      // hub state released
            Assert.Contains("leave", signaling.Calls);       // browser connection stopped
            Assert.Contains("closeAll", media.Calls);
            Assert.Contains("stopLocalStream", media.Calls); // mic freed
            Assert.Equal(CallPhase.Idle, session.Phase);
            Assert.Equal(TransportState.Disconnected, session.Transport);

            // re-join through the same session/bridge
            await session.StartAsync("/hub", "alice", "Lounge");

            Assert.Equal(2, signaling.Calls.Count(c => c.StartsWith("start:")));
            Assert.Equal(TransportState.Connected, session.Transport);
        }
    }

    // ────────────────────────── Test doubles ──────────────────────────
    // (FakeMedia / FakeSignaling now live in TestDoubles.cs — T7.)
}
