using Microsoft.AspNetCore.SignalR;
using WowzaSample.Models;
using WowzaSample.Services;
using Microsoft.AspNetCore.Authorization;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace WowzaSample.Hubs
{
    /// <summary>
    /// Signaling state machine. All shared state lives in the thread-safe
    /// <see cref="ICallRegistry"/> singleton; this class only validates and
    /// emits client events.
    /// </summary>
    [Authorize] // S2: only authenticated cookies may join the lobby / relay signals.
    public class WebRTCHub : Hub<IWebRTCHub>
    {
        private const string UnavailableMessage =
            "Signaling service is temporarily unavailable — please retry.";

        // B8: the room-name shape whitelist (see Join).
        internal const string DefaultRoom = "Main";

        internal static readonly System.Text.RegularExpressions.Regex RoomPattern =
            new(@"^[\p{L}\p{N}][\p{L}\p{N} ._-]{0,31}$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant |
                System.Text.RegularExpressions.RegexOptions.Compiled);

        // N6: counters for ops dashboards (dotnet-counters / EventListener / OTel).
        internal static readonly Meter Meter = new("WowzaWebRTC.Signaling", "1.0");
        internal static readonly Counter<long> Joins = Meter.CreateCounter<long>("signaling.joins", description: "Lobby joins");
        internal static readonly Counter<long> CallsStarted = Meter.CreateCounter<long>("signaling.calls.started", description: "Calls established (1:1 accept)");
        internal static readonly Counter<long> CallsEnded = Meter.CreateCounter<long>("signaling.calls.ended", description: "Calls destroyed");
        internal static readonly Counter<long> MeshJoins = Meter.CreateCounter<long>("signaling.calls.mesh-joins", description: "Joins into an existing call");
        internal static readonly Counter<long> Rejections = Meter.CreateCounter<long>("signaling.rejections", description: "Capacity/availability rejections");

        private readonly ICallRegistry _registry;
        private readonly IUserListBroadcaster _broadcaster;
        private readonly ILogger<WebRTCHub> _logger;
        private readonly ICdrWriter _cdr;

        public WebRTCHub(ICallRegistry registry, IUserListBroadcaster broadcaster,
            ILogger<WebRTCHub> logger, ICdrWriter cdr)
        {
            _registry = registry;
            _broadcaster = broadcaster;
            _logger = logger;
            _cdr = cdr;
        }

        /// <summary>
        /// Joins a lobby room and returns the server-side connection id — with
        /// skipNegotiation (P7/T2) the JS client cannot read
        /// connection.connectionId, so the hub is the source of truth
        /// (E2E bug found by T1).
        /// An EMPTY return means the join was REJECTED (S3 lobby full / backend
        /// down) — the client must treat it as a failed start, not a connection
        /// (the human-readable reason still arrives via callDeclined).
        /// N9: SignalR group membership scopes all room traffic.
        /// </summary>
        public async Task<string> Join(string username, string room)
        {
            // B8: rooms are a CLIENT-SUPPLIED namespace (SignalR groups + Redis
            // index members). Empty -> default; bad shape -> REJECT with a
            // reason instead of the old silent fallback to "Main" (typing
            // "room/7" meant unknowingly sharing with everyone). Rooms are
            // case-sensitive labels; the shape whitelist keeps arbitrary
            // strings out of group names and stored JSON.
            room = (room ?? string.Empty).Trim();
            if (room.Length == 0)
            {
                room = DefaultRoom;
            }
            else if (!RoomPattern.IsMatch(room))
            {
                Rejections.Add(1);
                await Clients.Caller.callDeclined(
                    new User { Username = username, ConnectionId = Context.ConnectionId },
                    "Room names may use letters, digits, spaces, dot, dash or underscore (1-32 chars).");
                return string.Empty;
            }

            // FIX: the login form caps the ACCOUNT at 32 chars, but the display
            // name arrives from the client unchecked — a hostile tab could shove
            // arbitrary blobs into every presence frame + Redis JSON blob.
            username = (username ?? string.Empty).Trim();
            if (username.Length is 0 or > 32)
            {
                Rejections.Add(1);
                await Clients.Caller.callDeclined(
                    new User { Username = username, ConnectionId = Context.ConnectionId },
                    "A display name of 1-32 characters is required.");
                return string.Empty;
            }

            try
            {
                // B9: the display name is how people find each other (dial
                // buttons, chat archive keys, CDR rows all take it verbatim) —
                // two "Alice"s in one lobby made all three ambiguous. Suffix
                // collisions room-locally, case-insensitively.
                var taken = await _registry.GetUserListSnapshotAsync(room) ?? [];
                username = UniqueName(username, taken.Where(u => u.ConnectionId != Context.ConnectionId));

                // Add the new user
                var joined = await _registry.TryAddUserAsync(new User
                {
                    Username = username,
                    ConnectionId = Context.ConnectionId,
                    Room = room,
                });

                if (!joined)
                {
                    // S3 + B8: user cap or room cap reached — reject politely.
                    _logger.LogInformation("Join rejected (capacity): {Username} {ConnectionId} room {Room}", username, Context.ConnectionId, room);
                    Rejections.Add(1);
                    await Clients.Caller.callDeclined(
                        new User { Username = username, ConnectionId = Context.ConnectionId },
                        "The lobby is full or the room budget is exhausted — try again later.");
                    return string.Empty;
                }

                Joins.Add(1);
                _logger.LogDebug("Join: {Username} {ConnectionId} room {Room}", username, Context.ConnectionId, room);

                // N9: join the SignalR group BEFORE the delta stream continues.
                await Groups.AddToGroupAsync(Context.ConnectionId, room);

                // D1: the lobby moves via deltas; give THIS client one authoritative
                // full list of ITS ROOM (it missed every prior delta).
                await Clients.Caller.updateUserList((await _registry.GetUserListSnapshotAsync(room) ?? []).ConvertAll(u => u.ToWire()));
                SendUserListUpdate();

                return Context.ConnectionId;
            }
            catch (CallStateUnavailableException ex)
            {
                // T: state backend down even after retries — degrade, never fault the circuit.
                _logger.LogWarning(ex, "Join degraded: {Username}", username);
                await Clients.Caller.callDeclined(
                    new User { Username = username, ConnectionId = Context.ConnectionId },
                    UnavailableMessage);
                return string.Empty;
            }
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            _logger.LogDebug("Disconnect: {ConnectionId}", Context.ConnectionId);

            // Hang up any calls the user is in
            await HangUpCore("disconnect"); // best-effort even when the backend is down (T)

            try
            {
                // Remove the user
                await _registry.RemoveUserAsync(Context.ConnectionId);

                // Send down the new user list to all clients
                SendUserListUpdate();
            }
            catch (CallStateUnavailableException ex)
            {
                // T: Redis down at disconnect time — presence expires via TTL (C1).
                _logger.LogWarning(ex, "Disconnect cleanup degraded: {ConnectionId}", Context.ConnectionId);
            }

            await base.OnDisconnectedAsync(exception);
        }

        public async Task CallUser(string targetConnectionId)
        {
            try
            {
                await CallUserCore(targetConnectionId);
            }
            catch (CallStateUnavailableException ex)
            {
                _logger.LogWarning(ex, "CallUser degraded: {ConnectionId} -> {Target}", Context.ConnectionId, targetConnectionId);
                await Clients.Caller.callDeclined(
                    new User { ConnectionId = targetConnectionId }, UnavailableMessage);
            }
        }

        private async Task CallUserCore(string targetConnectionId)
        {
            var callingUser = await _registry.FindUserAsync(Context.ConnectionId);
            var targetUser = await _registry.FindUserAsync(targetConnectionId);

            // Make sure the person we are trying to call is still here
            if (targetUser == null)
            {
                // If not, let the caller know
                await Clients.Caller.callDeclined(new User { ConnectionId = targetConnectionId }, "The user you called has left.");
                return;
            }

            // And that they aren't already in a call
            if (await _registry.IsInCallAsync(targetUser.ConnectionId))
            {
                // M1 (mesh): dialing a busy user joins their call — provided the
                // caller is free and the join is accepted by the registry.
                if (callingUser is not null && callingUser.Room == targetUser.Room
                    && !await _registry.IsInCallAsync(callingUser.ConnectionId))
                {
                    var others = await _registry.JoinCallAsync(callingUser, targetUser.ConnectionId);
                    if (others is not null)
                    {
                        MeshJoins.Add(1);
                        foreach (var member in others)
                        {
                            await Clients.Client(member.ConnectionId).callJoined(callingUser.ToWire());
                        }

                        await Clients.Caller.callStarted(others.ConvertAll(u => u.ToWire()));
                        _logger.LogDebug("JoinCall: {Joiner} -> call of {Member}", callingUser.ConnectionId, targetUser.ConnectionId);
                        SendUserListUpdate();
                        return;
                    }
                }

                await Clients.Caller.callDeclined(targetUser.ToWire(), string.Format("{0} is already in a call.", targetUser.Username));
                return;
            }

            // N9: cross-room dialing is invisible — treat the target as gone.
            if (callingUser is not null && callingUser.Room != targetUser.Room)
            {
                await Clients.Caller.callDeclined(targetUser.ToWire(), "The user you called is in a different room.");
                return;
            }

            // They are here, so tell them someone wants to talk
            if (callingUser != null)
            {
                await Clients.Client(targetConnectionId).incomingCall(callingUser.ToWire());

                // Create an offer
                if (!await _registry.TryAddOfferAsync(callingUser, targetUser))
                {
                    // S3: caller has too many unanswered calls outstanding.
                    _logger.LogInformation("CallUser rejected (pending cap): {ConnectionId} -> {Target}", Context.ConnectionId, targetConnectionId);
                    await Clients.Caller.callDeclined(targetUser.ToWire(), "You have too many pending calls — hang up first.");
                }
            }
        }

        public async Task AnswerCall(bool acceptCall, string targetConnectionId)
        {
            try
            {
                await AnswerCallCore(acceptCall, targetConnectionId);
            }
            catch (CallStateUnavailableException ex)
            {
                _logger.LogWarning(ex, "AnswerCall degraded: {ConnectionId} -> {Target}", Context.ConnectionId, targetConnectionId);
                await Clients.Caller.callDeclined(
                    new User { ConnectionId = targetConnectionId }, UnavailableMessage);
            }
        }

        private async Task AnswerCallCore(bool acceptCall, string targetConnectionId)
        {
            var callingUser = await _registry.FindUserAsync(Context.ConnectionId);   // the answerer
            var targetUser = await _registry.FindUserAsync(targetConnectionId); // the original caller

            // This can only happen if the server-side came down and clients were cleared, while the user
            // still held their browser session.
            if (callingUser == null)
            {
                return;
            }

            // Make sure the original caller has not left the page yet
            if (targetUser == null)
            {
                await Clients.Caller.callEnded(new User { ConnectionId = targetConnectionId }, "The other user in your call has left.");
                return;
            }

            // Send a decline message if the callee said no
            if (acceptCall == false)
            {
                // FIX: the offer had to die with the decline. Left behind, it
                // (a) kept counting against the CALLER's pending-offer cap (S3)
                // — three declines and a user could not dial anyone without a
                // reload — and (b) in Redis mode the caller's Touch heartbeat
                // renewed that stale offer's TTL forever.
                await _registry.RemoveOfferAsync(targetUser.ConnectionId, callingUser.ConnectionId);
                await Clients.Client(targetConnectionId).callDeclined(callingUser.ToWire(), string.Format("{0} did not accept your call.", callingUser.Username));
                return;
            }

            // Make sure there is still an active offer.  If there isn't, then the other use hung up before the Callee answered.
            var offerCount = await _registry.RemoveOfferAsync(targetUser.ConnectionId, callingUser.ConnectionId);
            if (offerCount < 1)
            {
                await Clients.Caller.callEnded(targetUser.ToWire(), string.Format("{0} has already hung up.", targetUser.Username));
                return;
            }

            // Atomically claim the call: fails if either party is already in one
            // (the original caller having accepted someone else's call is the common case).
            if (!await _registry.TryStartCallAsync(callingUser, targetUser))
            {
                await Clients.Caller.callDeclined(targetUser.ToWire(), string.Format("{0} chose to accept someone elses call instead of yours :(", targetUser.Username));
                return;
            }

            CallsStarted.Add(1);

            // Remove all the other offers for the call initiator, in case they have multiple calls out
            await _registry.RemoveOffersByCallerAsync(targetUser.ConnectionId);

            // Tell the original caller that the call was accepted
            await Clients.Client(targetConnectionId).callAccepted(callingUser.ToWire());

            // Update the user list, since these two are now in a call
            SendUserListUpdate();
        }

        // #13: one HangUp surface; qualityJson is optional (old bridges may
        // invoke("HangUp") with zero args — SignalR pads the default).
        public async Task HangUp(string? qualityJson = null)
        {
            try
            {
                await HangUpCore("hangup", qualityJson);
            }
            catch (CallStateUnavailableException ex)
            {
                // T: hanging up is best-effort; TTL cleanup covers the rest.
                _logger.LogWarning(ex, "HangUp degraded: {ConnectionId}", Context.ConnectionId);
            }
        }

        private async Task HangUpCore(string endReason, string? qualityJson = null)
        {
            var callingUser = await _registry.FindUserAsync(Context.ConnectionId);

            if (callingUser == null)
            {
                return;
            }

            // Leave the call (if any); the registry drops it when fewer than two remain
            var outcome = await _registry.LeaveCallAsync(callingUser.ConnectionId);
            var peers = outcome.Peers;

            // Send a hang up message to each user still in the call
            foreach (var user in peers)
            {
                await Clients.Client(user.ConnectionId).callEnded(callingUser.ToWire(), string.Format("{0} has hung up.", callingUser.Username));
            }

            // CDR: record the call exactly once — by whoever destroys it.
            if (outcome.CallDestroyed && outcome.StartedUtc is { } started)
            {
                var participants = peers.Select(p => p.Username).Append(callingUser.Username).ToList();
                await _cdr.WriteAsync(new CallRecord(participants, started, DateTime.UtcNow, endReason, qualityJson));
                CallsEnded.Add(1);
                _logger.LogInformation("CDR: {Count}-participant call ended ({Reason}, {Seconds:N0}s)",
                    participants.Count, endReason, (DateTime.UtcNow - started).TotalSeconds);
            }

            // Remove all offers initiating from the caller
            await _registry.RemoveOffersByCallerAsync(callingUser.ConnectionId);

            SendUserListUpdate();
        }

        /// <summary>CDR: recent completed calls for the lobby panel — B10:
        /// scoped to the CALLER (the panel showed every stranger's conversations
        /// and their durations to everyone in the room).</summary>
        public async Task<List<CallSummary>> GetRecentCalls()
        {
            var me = (await _registry.FindUserAsync(Context.ConnectionId))?.Username;
            if (me is null)
            {
                return [];
            }

            // Over-fetch so filtering still fills ten rows for one participant
            // in a busy lobby.
            var records = await _cdr.RecentAsync(100);
            return records
                .FindAll(r => r.ParticipantNames.Contains(me, StringComparer.OrdinalIgnoreCase))
                .Take(10)
                .ToList();
        }

        // WebRTC Signal Handler
        public async Task SendSignal(string signal, string targetConnectionId)
        {
            try
            {
                await SendSignalCore(signal, targetConnectionId);
            }
            catch (CallStateUnavailableException ex)
            {
                // T: drop the relay; peers reconnect/reoffer after recovery.
                _logger.LogWarning(ex, "SendSignal degraded -> {Target}", targetConnectionId);
            }
        }

        private async Task SendSignalCore(string signal, string targetConnectionId)
        {
            // Round-3 #1/#2: ONE validated atomic check replaces the former
            // Touch + 2x FindUser + AreInSameCall (5-6 store round-trips per
            // trickle candidate in Redis mode; the TTL touch inside runs at
            // most once per 30 s). Null = a peer left or no shared call —
            // the frame is dropped exactly like the old branch chain did.
            var sender = await _registry.RelayCheckAsync(Context.ConnectionId, targetConnectionId);
            if (sender is not null)
            {
                // These folks are in a call together, let's let em talk WebRTC
                await Clients.Client(targetConnectionId).receiveSignal(sender, signal);
            }
        }

        /// <summary>C1: lightweight heartbeat (every ~20 s from the browser) that
        /// keeps distributed presence/call/offer TTLs alive for this connection.</summary>
        public async ValueTask Touch()
        {
            try
            {
                await _registry.TouchAsync(Context.ConnectionId);
            }
            catch (CallStateUnavailableException ex)
            {
                _logger.LogDebug(ex, "Touch degraded: {ConnectionId}", Context.ConnectionId);
            }
        }

        #region Private Helpers

        /// <summary>B9: first free variant of <paramref name="baseName"/> in the
        /// room ("Alice" → "Alice (2)" → "Alice (3)"…), always ≤ 32 chars.</summary>
        private static string UniqueName(string baseName, IEnumerable<User> taken)
        {
            var names = new HashSet<string>(taken.Select(u => u.Username), StringComparer.OrdinalIgnoreCase);
            if (!names.Contains(baseName))
            {
                return baseName;
            }

            for (var n = 2; n < 1000; n++)
            {
                var suffix = string.Concat(" (", n, ")");
                var candidate = string.Create(
                    Math.Min(baseName.Length, 32 - suffix.Length) + suffix.Length,
                    (baseName, suffix),
                    static (span, s) =>
                    {
                        var cut = s.baseName.Length;
                        if (cut + s.suffix.Length > 32)
                        {
                            cut = 32 - s.suffix.Length;
                        }

                        s.baseName.AsSpan(0, cut).CopyTo(span);
                        s.suffix.CopyTo(span[cut..]);
                    });

                if (!names.Contains(candidate))
                {
                    return candidate;
                }
            }

            return baseName; // pathological: 999 name collisions in one room
        }

        private void SendUserListUpdate()
        {
            // Coalesced broadcast: the broadcaster snapshots the registry
            // (recomputing InCall flags under the lock) and emits at most one
            // per-room DELTA pass (userJoined/userLeft/userBusy) per burst.
            _broadcaster.NotifyChanged();
        }

        #endregion
    }
}
