using System.Text.Json;
using System.Text.Json.Nodes;
using WowzaSample.Components.Dialogs;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>Transport (signaling connection) lifecycle of a <see cref="CallSession"/>.</summary>
public enum TransportState { Initializing, Connected, Reconnecting, Disconnected }

/// <summary>Call lifecycle phase of a <see cref="CallSession"/>.</summary>
public enum CallPhase { Idle, Calling, InCall }

/// <summary>
/// Testable call state machine extracted from Home.razor: orchestrates
/// <see cref="ISignaling"/> + <see cref="IMediaBridge"/> for the full
/// join → call → answer → SDP/ICE exchange → hang-up flow, plus the call timer.
/// The UI component only renders state and forwards user actions; all JS
/// interop (media, signaling, even document.title via the media bridge) is hidden from the UI.
/// </summary>
public sealed class CallSession : IAsyncDisposable
{
    public const string DefaultTitle = "WebRTC Audio Caller";

    private readonly IMediaBridge _media;
    private readonly ISignaling _signaling;
    private readonly ToastService _toast;

    private User? _incomingCaller;
    private bool _wired;
    // FIX: the mic used to be acquired once at join and held FOREVER (recording
    // indicator lit even when disconnected). Released when the transport dies
    // for good; lazily re-acquired on the next dial/accept.
    private bool _micLive;
    private CancellationTokenSource? _ringCts;
    // FIX (R3 symmetry): the CALLER had a 30 s auto-recover, but an ignored
    // INCOMING call left the dialog + ringing loop hanging indefinitely (the
    // caller's own timeout never notifies the callee — it is not in a call).
    private CancellationTokenSource? _incomingCts;
    private readonly TimeSpan _ringTimeout;
    // T1/M2: our perfect-negotiation role per partner (true = polite).
    // Recorded when the call direction is decided — BEFORE any signal can
    // arrive — so a stray early OnSignalReceived cannot default the role.
    private readonly Dictionary<string, bool> _peerPolite = [];

    public CallSession(IMediaBridge media, ISignaling signaling, ToastService toast,
        TimeSpan? ringTimeout = null)
    {
        _media = media;
        _signaling = signaling;
        _toast = toast;
        // R3: an unanswered CallUser auto-recovers to idle after this long.
        _ringTimeout = ringTimeout ?? TimeSpan.FromSeconds(30);
    }

    // ── Observable state ──

    public IReadOnlyList<User> Users { get; private set; } = [];
    public TransportState Transport { get; private set; } = TransportState.Initializing;
    public string TransportMessage { get; private set; } = "Initializing...";
    public CallPhase Phase { get; private set; } = CallPhase.Idle;
    // M2: mesh-aware — a call may hold several partners; Partner exposes the
    // first for the 1:1 UI affordances (timer/status labels).
    public IReadOnlyList<User> Partners { get; private set; } = [];
    public User? Partner => Partners.Count > 0 ? Partners[0] : null;
    public bool Muted { get; private set; }
    public bool RtcConnected { get; private set; }
    // C1: in-call text chat carried over the P2P DataChannels (never the hub).
    public IReadOnlyList<ChatLine> Chat { get; private set; } = [];
    public event Func<ChatLine, Task>? ChatReceived;

    // #12: "X is typing…" hint (control frame on the chat channel; cleared
    // after a short quiet period).
    public string? TypingPartner { get; private set; }
    private DateTime _lastTypingSentUtc;
    private int _typingClearToken;
    private const char TypingControlPrefix = '\u001E';
    // CDR: recent completed calls, loaded once after connecting.
    public IReadOnlyList<CallSummary> RecentCalls { get; private set; } = [];
    // N9: the lobby room this session joined.
    public string Room { get; private set; } = "Main";
    // W1: whether the local mic is being published to Wowza (WHIP).
    public bool PublishingToWowza { get; private set; }
    // N10: whether my display is being shared to all live legs.
    public bool Sharing { get; private set; }
    // N6: live per-leg quality, refreshed every 5 s while in a call.
    public IReadOnlyList<PeerQuality> Quality { get; private set; } = [];
    /// <summary>#11: local microphone level 0..1, refreshed with the quality poll.</summary>
    public double MicLevel { get; private set; }
    private CancellationTokenSource? _qualityCts;
    /// <summary>UTC instant the active call started (null when idle). The 1s
    /// duration ticker lives in the CallTimer component so ticking never
    /// re-renders the whole page over the circuit.</summary>
    public DateTime? CallStartUtc { get; private set; }
    public string? MyConnectionId => _signaling.MyConnectionId;

    public string StatusText => Phase switch
    {
        CallPhase.Calling => $"Calling {Partner?.Username}...",
        CallPhase.InCall => "In Call",
        _ when Transport == TransportState.Disconnected => "Disconnected",
        _ => "Idle",
    };

    // ── UI events ──

    /// <summary>Raised after any state change; the UI re-renders.</summary>
    public event Action? Changed;

    /// <summary>Raised when someone dials us; the UI shows the accept/decline dialog.</summary>
    public event Action<User>? IncomingCallReceived;

    /// <summary>Raised when <see cref="StartAsync"/> fails so the UI can offer a retry.</summary>
    public event Action? StartFailed;

    // ── Lifecycle ──

    /// <summary>Acquire the microphone and connect to the signaling hub.</summary>
    public async Task StartAsync(string hubUrl, string username, string room = "Main")
    {
        try
        {
            SetTransport(TransportState.Initializing, "Requesting microphone access...");
            await _media.InitializeAsync();
            var deviceLabel = await _media.GetUserMediaAsync();
            _micLive = true;
            _toast.ShowSuccess($"Microphone ready: {deviceLabel}");

            SetTransport(TransportState.Initializing, "Connecting to signaling server...");
            WireSignalingEvents();
            Room = string.IsNullOrWhiteSpace(room) ? "Main" : room.Trim();
            await _signaling.StartAsync(hubUrl, username, Room);

            SetTransport(TransportState.Connected, $"Connected as {username}");
            Phase = CallPhase.Idle;
            Notify();

            // CDR: best-effort recent-calls panel (never blocks the lobby).
            try
            {
                RecentCalls = await _signaling.GetRecentCallsAsync();
                Notify();
            }
            catch (Exception ex)
            {
                // The recent-calls panel is optional; ignore fetch failures.
                System.Diagnostics.Debug.WriteLine($"recent calls unavailable: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            SetTransport(TransportState.Disconnected, $"Connection failed: {ex.Message}");
            _toast.ShowError($"Failed to connect: {ex.Message}");
            StartFailed?.Invoke();
        }
    }

    // ── User actions ──

    public async Task CallAsync(User user)
    {
        if (Transport != TransportState.Connected
            || Phase != CallPhase.Idle
            || user.ConnectionId == MyConnectionId)
        {
            return;
        }

        if (!await EnsureMicAsync())
        {
            return; // mic gone (device unplugged / permission revoked) — stay idle
        }

        Phase = CallPhase.Calling;
        Partners = [user];
        Notify();

        _peerPolite[user.ConnectionId] = false; // we dialed → impolite
        await _signaling.CallUserAsync(user.ConnectionId);
        StartRingTimeout();
    }

    /// <summary>Accept the pending incoming call and start the SDP exchange as answerer.</summary>
    public async Task AcceptIncomingAsync()
    {
        var caller = _incomingCaller;
        _incomingCaller = null;
        if (caller is null)
        {
            return;
        }

        if (!await EnsureMicAsync())
        {
            await DeclineIncomingAsync(); // can't talk without a mic
            return;
        }

        await _media.StopRingtoneAsync();
        await _media.SetTitleAsync(DefaultTitle);

        CancelIncomingTimeout();
        Phase = CallPhase.InCall;
        Partners = [caller];
        Notify();

        _peerPolite[caller.ConnectionId] = true; // we answered → polite
        await _signaling.AnswerCallAsync(true, caller.ConnectionId);
        // T1: we answered, so WE are the polite peer; the bridge negotiates.
        await StartPeerAsync(caller.ConnectionId, polite: true);
        CallStartUtc = DateTime.UtcNow;
        CancelRingTimeout();
    }

    public async Task DeclineIncomingAsync()
    {
        var caller = _incomingCaller;
        _incomingCaller = null;
        CancelIncomingTimeout();

        await _media.StopRingtoneAsync();
        await _media.SetTitleAsync(DefaultTitle);

        if (caller is not null)
        {
            await _signaling.AnswerCallAsync(false, caller.ConnectionId);
        }
    }

    public async Task HangUpAsync()
    {
        if (Phase == CallPhase.Idle)
        {
            return;
        }

        await _signaling.HangUpAsync(BuildQualitySummary()); // #13
        await _media.CloseAllConnectionsAsync();

        ResetCallState();
        await _media.SetTitleAsync(DefaultTitle);
        Notify();
    }

    /// <summary>#13: fold the last quality samples into a tiny CDR summary.</summary>
    private string? BuildQualitySummary()
    {
        if (Quality.Count == 0)
        {
            return null;
        }

        var rtts = Quality.Where(q => q.RttMs is int r).Select(q => q.RttMs!.Value).ToList();
        return JsonSerializer.Serialize(new
        {
            legs = Quality.Count,
            avgRttMs = rtts.Count > 0 ? (int?)rtts.Average() : null,
            maxLossPct = Math.Round(Quality.Max(q => q.LossPct), 1),
            avgKbps = (int)Quality.Average(q => (double)q.Kbps),
        });
    }

    public async Task ToggleMuteAsync()
    {
        Muted = await _media.ToggleMuteAsync();
        Notify();
    }

    /// <summary>E26: leave the lobby entirely — hang up if needed, drop the
    /// signaling connection, release the microphone. StartAsync can run again
    /// (the UI re-shows the name prompt).</summary>
    public async Task LeaveLobbyAsync()
    {
        if (Phase != CallPhase.Idle)
        {
            await HangUpAsync();
        }

        CancelIncomingTimeout();
        _incomingCaller = null;
        await _signaling.LeaveAsync();
        await ReleaseMicAsync();
        ResetCallState();
        SetTransport(TransportState.Disconnected, "Left the lobby.");
        Notify();
    }

    // ── W1: Wowza WHIP ingest toggle ──

    public async Task ToggleWowzaPublishAsync()
    {
        try
        {
            if (PublishingToWowza)
            {
                await _media.WhipStopAsync();
                PublishingToWowza = false;
                _toast.ShowInfo("Stopped publishing to Wowza.");
            }
            else
            {
                if (await _media.WhipPublishAsync())
                {
                    PublishingToWowza = true;
                    _toast.ShowSuccess("Publishing to Wowza (WHIP).");
                }
            }
        }
        catch (Exception ex)
        {
            _toast.ShowError(ex.Message);
        }

        Notify();
    }

    // ── N10: screen share toggle ──

    public async Task ToggleShareAsync()
    {
        try
        {
            if (Sharing)
            {
                await _media.StopShareAsync();
                Sharing = false;
                _toast.ShowInfo("Stopped sharing your screen.");
            }
            else
            {
                if (await _media.StartShareAsync())
                {
                    Sharing = true;
                    _toast.ShowSuccess("Sharing your screen with everyone in the call.");
                }
                else
                {
                    _toast.ShowError("Screen share was cancelled or denied.");
                }
            }
        }
        catch (Exception ex)
        {
            _toast.ShowError(ex.Message);
        }

        Notify();
    }
    // ── Signaling event handlers ──

    private void WireSignalingEvents()
    {
        if (_wired) return;
        _wired = true;

        _signaling.OnUserListUpdated += users => { Users = users; Notify(); return Task.CompletedTask; };

        // D1: incremental lobby updates (all operations are idempotent so a
        // delta racing a full sync can never corrupt the list).
        _signaling.OnUserJoined += user =>
        {
            var list = Users.ToList();
            var i = list.FindIndex(u => u.ConnectionId == user.ConnectionId);
            if (i >= 0) list[i] = user; else list.Add(user);
            Users = list;
            Notify();
            return Task.CompletedTask;
        };
        _signaling.OnUserLeft += connectionId =>
        {
            var list = Users.Where(u => u.ConnectionId != connectionId).ToList();
            Users = list;
            Notify();
            return Task.CompletedTask;
        };
        _signaling.OnUserBusy += (connectionId, inCall) =>
        {
            var me = Users.FirstOrDefault(u => u.ConnectionId == connectionId);
            if (me is not null) me.InCall = inCall;
            Notify();
            return Task.CompletedTask;
        };

        _signaling.OnIncomingCall += OnIncomingCallAsync;
        _signaling.OnCallAccepted += OnCallAcceptedAsync;
        _signaling.OnCallStarted += OnCallStartedAsync;
        _signaling.OnCallJoined += OnCallJoinedAsync;
        _signaling.OnCallDeclined += OnCallDeclinedAsync;
        _signaling.OnCallEnded += OnCallEndedAsync;
        _signaling.OnSignalReceived += OnSignalReceivedAsync;
        _signaling.OnReconnecting += _ => { OnTransportLost("Connection lost. Reconnecting...", TransportState.Reconnecting); return Task.CompletedTask; };
        _signaling.OnReconnected += OnReconnectedAsync;
        // #10: honest UI while the announced restart + R4 cold-reconnect plays out.
        _signaling.OnServerShutdown += reason =>
        {
            SetTransport(TransportState.Reconnecting, "Server is updating — reconnecting…");
            _toast.ShowWarning(reason);
            return Task.CompletedTask;
        };
        _signaling.OnDisconnected += async _ =>
            await OnTransportLostAsync("Disconnected from signaling server.", TransportState.Disconnected);

        _media.OnIceCandidate += async (partnerId, candidateJson) =>
        {
            var payload = JsonSerializer.Serialize(new
            {
                candidate = candidateJson is null ? null : JsonNode.Parse(candidateJson),
            });
            await _signaling.SendSignalAsync(payload, partnerId);
        };

        _media.OnPeerState += OnPeerStateAsync;
        _media.OnChat += OnChatAsync;

        // #15: M toggles mute, H hangs up — only meaningful in a call.
        _media.OnHotkey += async key =>
        {
            switch (key)
            {
                case "m" when Phase == CallPhase.InCall:
                    await ToggleMuteAsync();
                    break;
                case "h" when Phase != CallPhase.Idle:
                    await HangUpAsync();
                    break;
            }
        };

        // WHIP publishes that die inside the bridge (ICE failure, ingest went
        // away) must flip our UI flag too — the toggle button would otherwise
        // claim "Publishing" forever.
        _media.OnWhipStopped += () =>
        {
            if (PublishingToWowza)
            {
                PublishingToWowza = false;
                _toast.ShowWarning("Wowza publish was interrupted (media path failed).");
                Notify();
            }
        };

        // T1: the bridge owns SDP negotiation (perfect negotiation); whatever
        // offer/answer it produces is simply relayed over the hub.
        _media.OnLocalDescription += async (partnerId, descriptionJson) =>
            await _signaling.SendSignalAsync(descriptionJson, partnerId);
    }

    // R2: the media plane (WebRTC) is the ground truth for a live call —
    // when the peer connection dies, tear the call down instead of leaving
    // the UI stuck on "In Call".
    private async Task OnPeerStateAsync(string partnerId, string state)
    {
        switch (state)
        {
            case "connected":
                if (Phase == CallPhase.InCall && Partners.Any(p => p.ConnectionId == partnerId))
                {
                    RtcConnected = true;
                    Notify();
                }
                break;

            case "failed":
            case "disconnected":
            case "closed":
                // M2 mesh: losing one peer only ends the session when fewer
                // than two participants remain; otherwise drop that partner.
                if (Phase == CallPhase.InCall && Partners.Any(p => p.ConnectionId == partnerId))
                {
                    var lost = Partners.First(p => p.ConnectionId == partnerId);
                    if (Partners.Count >= 2)
                    {
                        Partners = Partners.Where(p => p.ConnectionId != partnerId).ToList();
                        _toast.ShowWarning($"Lost {lost.Username} ({state}).");
                        Notify();
                    }
                    else
                    {
                        _toast.ShowWarning($"Call to {lost.Username} was lost ({state}).");
                        await HangUpAsync();
                    }
                }
                break;
        }
    }

    private Task OnChatAsync(string partnerId, string text)
    {
        // #12: control frames never enter the transcript.
        if (text.Length > 0 && text[0] == TypingControlPrefix)
        {
            TypingPartner = Partners.FirstOrDefault(p => p.ConnectionId == partnerId)?.Username ?? partnerId;
            Notify();
            var token = ++_typingClearToken;
            _ = ClearTypingAfterAsync(token);
            return Task.CompletedTask;
        }

        var name = Partners.FirstOrDefault(p => p.ConnectionId == partnerId)?.Username ?? partnerId;
        var line = new ChatLine(partnerId, name, text, DateTime.UtcNow);
        AppendChat(line);
        Notify();
        ChatReceived?.Invoke(line);
        return Task.CompletedTask;
    }

    /// <summary>C1: broadcast one chat line to every partner over their DataChannels.</summary>
    public async Task SendChatAsync(string text)
    {
        if (Phase != CallPhase.InCall)
        {
            return;
        }

        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 400)
        {
            return;
        }

        // FIX: hand to the legs FIRST — the old order echoed the line locally
        // even when no DataChannel would take it (message visibly "sent",
        // actually lost).
        var accepted = 0;
        foreach (var partner in Partners)
        {
            if (await _media.SendChatAsync(partner.ConnectionId, trimmed))
            {
                accepted++;
            }
        }

        if (accepted == 0)
        {
            _toast.ShowWarning("No chat channel is open for this call yet — message not sent.");
            return;
        }

        AppendChat(new ChatLine(MyConnectionId ?? "", _signaling.MyUsername ?? "me", trimmed, DateTime.UtcNow));
        Notify();
    }

    /// <summary>#12: chat-input keypress; broadcasts a typing hint to every
    /// open leg at most once per 2 s (staleness over replay).</summary>
    public async Task NotifyTypingAsync()
    {
        if (Phase != CallPhase.InCall)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (now - _lastTypingSentUtc < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastTypingSentUtc = now;
        foreach (var partner in Partners)
        {
            await _media.SendTypingAsync(partner.ConnectionId);
        }
    }

    private async Task ClearTypingAfterAsync(int token)
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (token == _typingClearToken && TypingPartner is not null)
        {
            TypingPartner = null;
            Notify();
        }
    }

    // A7: bound the in-call transcript — an unbounded spread copy grew O(n)
    // per line in long conferences. Newest MaxChatLines survive; the durable
    // browser archive keeps its own 200-line cap (Home).
    private const int MaxChatLines = 500;

    private void AppendChat(ChatLine line)
    {
        Chat = Chat.Count >= MaxChatLines
            ? [.. Chat.Skip(Chat.Count - MaxChatLines + 1), line]
            : [.. Chat, line];
    }

    private async Task OnIncomingCallAsync(User caller)
    {
        // FIX: an incoming while we are dialling or in a call must not steal
        // the single dialog slot — politely decline; the live call continues.
        if (Phase != CallPhase.Idle)
        {
            await _signaling.AnswerCallAsync(false, caller.ConnectionId);
            return;
        }

        // FIX: the dialog holds ONE pending caller — a second incoming used to
        // silently overwrite the first, orphaning its offer until the caller's
        // ring timeout. Auto-decline the stale one before adopting the new.
        var previous = _incomingCaller;
        if (previous is not null && previous.ConnectionId != caller.ConnectionId)
        {
            // DeclineIncomingAsync consumes _incomingCaller (== previous) itself.
            await DeclineIncomingAsync();
        }

        _incomingCaller = caller;
        IncomingCallReceived?.Invoke(caller);

        await _media.PlayRingtoneAsync();
        await _media.SetTitleAsync($"📞 Incoming Call — {caller.Username}");
        StartIncomingTimeout();
    }

    private async Task OnCallAcceptedAsync(User acceptingUser)
    {
        // FIX: the registry only marks busy at call START — we can be dialed
        // while still RINGING someone and get accepted simultaneously; entering
        // a call releases any pending incoming instead of stacking dialogs.
        if (_incomingCaller is not null)
        {
            await DeclineIncomingAsync();
        }

        Phase = CallPhase.InCall;
        Partners = [acceptingUser];
        Notify();

        _peerPolite[acceptingUser.ConnectionId] = false; // we dialed → impolite
        // T1: we dialed, so we are the impolite peer (our offer wins on collision).
        await StartPeerAsync(acceptingUser.ConnectionId, polite: false);
        CallStartUtc = DateTime.UtcNow;
        CancelRingTimeout();
    }

    // M2: WE joined someone else's call — set up impolite peers with every
    // member (perfect negotiation then produces one offer per peer).
    private async Task OnCallStartedAsync(List<User> members)
    {
        if (_incomingCaller is not null)
        {
            await DeclineIncomingAsync(); // same exclusivity as OnCallAccepted
        }

        Phase = CallPhase.InCall;
        Partners = members.ToList();
        Notify();

        foreach (var member in members)
        {
            _peerPolite[member.ConnectionId] = false; // we joined → impolite vs everyone
            await StartPeerAsync(member.ConnectionId, polite: false);
        }

        CallStartUtc = DateTime.UtcNow;
        CancelRingTimeout();
    }

    // M2: someone joined OUR call — set up a polite peer for them (they offer).
    private async Task OnCallJoinedAsync(User joiner)
    {
        if (!Partners.Any(p => p.ConnectionId == joiner.ConnectionId))
        {
            Partners = [.. Partners, joiner];
        }

        _peerPolite[joiner.ConnectionId] = true; // they initiate toward us → we are polite

        if (Phase != CallPhase.InCall)
        {
            Phase = CallPhase.InCall;
            CallStartUtc ??= DateTime.UtcNow;
        }

        Notify();

        await StartPeerAsync(joiner.ConnectionId, polite: true);
    }
    private async Task OnCallDeclinedAsync(User decliningUser, string reason)
    {
        CancelRingTimeout();
        ResetCallState();
        Notify();
        _toast.ShowWarning(reason);

        await _media.StopRingtoneAsync();
        await _media.SetTitleAsync(DefaultTitle);
    }

    private async Task OnCallEndedAsync(User user, string reason)
    {
        CancelRingTimeout();

        // M2 mesh: one peer hanging up only removes them from the session;
        // the call itself survives while at least two participants remain.
        if (Phase == CallPhase.InCall && Partners.Any(p => p.ConnectionId == user.ConnectionId))
        {
            Partners = Partners.Where(p => p.ConnectionId != user.ConnectionId).ToList();
            await _media.CloseConnectionAsync(user.ConnectionId);

            // Call survives as long as at least one other member remains
            // (Partners excludes ourselves).
            if (Partners.Count >= 1)
            {
                Notify();
                _toast.ShowInfo(reason);
                return;
            }
        }

        ResetCallState();
        Notify();

        await _media.CloseAllConnectionsAsync();
        _toast.ShowInfo(reason);
    }

    private async Task OnSignalReceivedAsync(User signalingUser, string signal)
    {
        // T1/M2: ensure the pc exists with the CORRECT recorded role (an early
        // signal may arrive before the accept path creates it).
        var polite = _peerPolite.TryGetValue(signalingUser.ConnectionId, out var p) ? p : true;
        await _media.CreatePeerConnectionAsync(signalingUser.ConnectionId, polite);

        using var doc = JsonDocument.Parse(signal);
        var root = doc.RootElement;

        // T1 E2E fix: the wire format for SDP frames is the RTCSessionDescription
        // JSON itself, {"type":"offer"|"answer","sdp":"…"} (MVC-era code wrapped
        // it in an extra {"sdp": …} envelope that the Blazor sender never used).
        if (root.TryGetProperty("type", out var type) &&
            root.TryGetProperty("sdp", out _) &&
            type.ValueKind == JsonValueKind.String)
        {
            await _media.SetRemoteDescriptionAsync(signalingUser.ConnectionId, signal);

            // T1: no explicit CreateAnswer here — the bridge's
            // onnegotiationneeded generates the answer and OnLocalDescription
            // relays it back over the hub. SDP applied → connecting.
            RtcConnected = true;
            Notify();
        }
        else if (root.TryGetProperty("candidate", out var candidate))
        {
            await _media.AddIceCandidateAsync(
                signalingUser.ConnectionId,
                candidate.ValueKind == JsonValueKind.Null ? null : candidate.GetRawText());
        }
    }

    private async Task OnReconnectedAsync(string connectionId)
    {
        SetTransport(TransportState.Connected, "Reconnected!");
        _toast.ShowSuccess("Reconnected to signaling server!");

        // Re-join the hub to restore correct user list state
        await _signaling.RejoinAsync();
    }

    // ── Helpers ──

    private Task StartPeerAsync(string partnerId, bool polite)
    {
        StartQualityPolling(); // N6: quality sampling runs while any leg exists
        return _media.CreatePeerConnectionAsync(partnerId, polite);
    }

    private void StartQualityPolling()
    {
        if (_qualityCts is not null)
        {
            return;
        }

        _qualityCts = new CancellationTokenSource();
        _ = RunQualityPollingAsync(_qualityCts.Token);
    }

    private void StopQualityPolling()
    {
        _qualityCts?.Cancel();
        _qualityCts?.Dispose();
        _qualityCts = null;
    }

    private async Task RunQualityPollingAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(ct))
            {
                // C15: ONE bridge hop per poll for the whole conference.
                var ids = Partners.Select(p => p.ConnectionId).ToList();
                var list = new List<PeerQuality>();
                double mic = 0;
                if (ParseStats(await _media.GetPeerStatsAllJsonAsync(JsonSerializer.Serialize(ids))) is { } report)
                {
                    mic = report.MicLevel;
                    foreach (var e in report.Entries)
                    {
                        list.Add(new PeerQuality(e.PartnerId, e.RttMs, Math.Round(e.LossPct, 1), e.Kbps, e.JitterMs, e.Level));
                    }
                }

                Quality = list;
                MicLevel = mic;
                Notify();
            }
        }
        catch (OperationCanceledException)
        {
            // polling stopped with the call
        }
    }

    /// <summary>Typed bridge contract for the peerStats payload (JS↔C# wire shape).</summary>
    private static readonly JsonSerializerOptions StatsOpts = new(JsonSerializerDefaults.Web);

    private static PeerStatsReport? ParseStats(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PeerStatsReport>(json, StatsOpts);
        }
        catch (JsonException)
        {
            return null; // malformed stats frame — skip this sample
        }
    }

    private void OnTransportLost(string message, TransportState state)
    {
        SetTransport(state, message);
        if (state == TransportState.Disconnected)
        {
            Phase = CallPhase.Idle;
            _toast.ShowError(message);
        }
        else
        {
            _toast.ShowWarning(message);
        }
    }

    private async Task OnTransportLostAsync(string message, TransportState state)
    {
        OnTransportLost(message, state);
        if (state != TransportState.Disconnected)
        {
            return;
        }

        // The hub hung us up server-side too; keep media ground-truth (R2) and
        // free the microphone so the OS recording light goes off.
        CancelRingTimeout();
        ResetCallState();
        _ = _media.CloseAllConnectionsAsync();
        await ReleaseMicAsync();
    }

    /// <summary>Ensure a live local mic stream; false (with a toast) when it cannot be re-acquired.</summary>
    private async Task<bool> EnsureMicAsync()
    {
        if (_micLive)
        {
            return true;
        }

        try
        {
            var label = await _media.GetUserMediaAsync();
            _micLive = true;
            _toast.ShowSuccess($"Microphone ready: {label}");
            return true;
        }
        catch (Exception ex)
        {
            _toast.ShowError($"Microphone unavailable: {ex.Message}");
            return false;
        }
    }

    private async Task ReleaseMicAsync()
    {
        if (!_micLive)
        {
            return;
        }

        _micLive = false;
        await _media.StopLocalStreamAsync();
    }

    private void ResetCallState()
    {
        Phase = CallPhase.Idle;
        Partners = [];
        Chat = [];
        Muted = false;
        RtcConnected = false;
        CallStartUtc = null;
        _peerPolite.Clear();
        Quality = [];
        MicLevel = 0;
        StopQualityPolling();
    }

    private void StartRingTimeout()
    {
        CancelRingTimeout();
        _ringCts = new CancellationTokenSource();
        _ = RunRingTimeoutAsync(_ringCts.Token);
    }

    private void CancelRingTimeout()
    {
        _ringCts?.Cancel();
        _ringCts?.Dispose();
        _ringCts = null;
    }

    private void StartIncomingTimeout()
    {
        CancelIncomingTimeout();
        _incomingCts = new CancellationTokenSource();
        _ = RunIncomingTimeoutAsync(_incomingCts.Token);
    }

    private void CancelIncomingTimeout()
    {
        _incomingCts?.Cancel();
        _incomingCts?.Dispose();
        _incomingCts = null;
    }

    private async Task RunIncomingTimeoutAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_ringTimeout, ct);
            if (_incomingCaller is { } caller)
            {
                _toast.ShowWarning($"Incoming call from {caller.Username} timed out — auto-declined.");
                await DeclineIncomingAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // answered / declined in time
        }
    }

    private async Task RunRingTimeoutAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_ringTimeout, ct);
            if (Phase == CallPhase.Calling)
            {
                _toast.ShowWarning($"{Partner?.Username} did not answer.");
                await HangUpAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Answered / declined / ended in time.
        }
    }

    private void SetTransport(TransportState state, string message)
    {
        Transport = state;
        TransportMessage = message;
        Notify();
    }

    private void Notify() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        CancelRingTimeout();
        CancelIncomingTimeout();
        StopQualityPolling();
        await _media.StopRingtoneAsync();
    }
}
