using Microsoft.AspNetCore.SignalR;
using WowzaSample.Hubs;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Requests a user-list broadcast. Cheap and non-blocking: hub methods call
/// this instead of awaiting a full-list send per event (perf P2). The fire
/// step computes a DIFF against the previously broadcast snapshot and sends
/// only userJoined / userLeft / userBusy deltas (D1) — O(changes) instead of
/// O(N) per event. Full-sync for fresh clients happens via the caller-targeted
/// updateUserList in <see cref="WebRTCHub.Join"/>.
/// </summary>
public interface IUserListBroadcaster
{
    void NotifyChanged();
}

/// <summary>
/// Coalesces lobby traffic: several state changes landing within
/// <see cref="CoalesceWindowMs"/> produce ONE pass of userJoined / userLeft /
/// userBusy DELTAS, each routed only to the affected room's SignalR group
/// (D1 + N9; O(changes) fan-out amortized over bursts, e.g. Join + Answer +
/// HangUp). The snapshot is taken when the timer fires, so it always reflects
/// the latest registry state and its InCall flags. updateUserList is NOT
/// broadcast here — it is the per-joiner full sync sent by
/// <see cref="Hubs.WebRTCHub.Join"/>.
/// </summary>
internal sealed class UserListBroadcaster : IUserListBroadcaster, IDisposable
{
    private const int CoalesceWindowMs = 100;

    // #4: deltas are computed against THIS instance's broadcast baseline; a
    // multi-instance deployment (or Redis TTL expiries nobody observed) can
    // therefore drift (ghost rows). A periodic per-room FULL frame bounds the
    // staleness — joiners are already self-healed by their authoritative
    // snapshot, this heals everyone else.
    internal TimeSpan FullSyncEvery { get; set; } = TimeSpan.FromMinutes(5);
    private DateTime _lastFullUtc = DateTime.UtcNow; // baseline fresh at startup

    private readonly IHubContext<WebRTCHub, IWebRTCHub> _hubContext;
    private readonly ICallRegistry _registry;
    private readonly Lock _gate = new();
    private Timer? _timer;
    // Value baseline (connId → (InCall, Room)). GetUserListSnapshot mutates
    // shared User instances, so keeping the previous List<User> would alias
    // live state; Room is kept for N9 per-room group fan-out.
    private Dictionary<string, (bool InCall, string Room)> _previous = [];

    public UserListBroadcaster(IHubContext<WebRTCHub, IWebRTCHub> hubContext, ICallRegistry registry)
    {
        _hubContext = hubContext;
        _registry = registry;
    }

    public void NotifyChanged()
    {
        lock (_gate)
        {
            // A pending timer already covers this change: it will snapshot
            // current state when it fires, so a late NotifyChanged still lands.
            _timer ??= new Timer(Fire, null, CoalesceWindowMs, Timeout.Infinite);
        }
    }

    private async void Fire(object? state)
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }

        // Fire-and-forget on purpose: hub methods must not wait on fan-out,
        // and IHubContext sends are thread-safe. Broadcast failures (host
        // shutdown mid-send) are logged-and-swallowed, never rethrown.
        try
        {
            var current = await _registry.GetUserListSnapshotAsync();

            if (DateTime.UtcNow - _lastFullUtc >= FullSyncEvery)
            {
                // #4: per-room FULL resync heals any missed left/busy deltas.
                _lastFullUtc = DateTime.UtcNow;
                foreach (var room in current.GroupBy(u => u.Room))
                {
                    await _hubContext.Clients.Group(room.Key)
                        .updateUserList([.. room.Select(u => u.ToWire())]);
                }
            }
            else
            {
                var (joined, left, busy) = Diff(_previous, current);

                // N9: every delta goes only to the affected user's room group.
                foreach (var user in joined)
                {
                    // Idempotent on the client (upsert): fresh joiners may also
                    // receive their own delta right after their full sync.
                    // C14: ToWire() — the snapshot entries are LIVE registry
                    // instances; SignalR serializes after our lock is gone.
                    await _hubContext.Clients.Group(user.Room).userJoined(user.ToWire());
                }

                foreach (var (connectionId, room) in left)
                {
                    await _hubContext.Clients.Group(room).userLeft(connectionId);
                }

                foreach (var (connectionId, inCall, room) in busy)
                {
                    await _hubContext.Clients.Group(room).userBusy(connectionId, inCall);
                }
            }

            _previous = current.ToDictionary(u => u.ConnectionId, u => (u.InCall, u.Room));
        }
        catch
        {
            // Fan-out must never crash the process (async void): swallow
            // shutdown races AND transport failures alike.
        }
    }

    private static (List<User> Joined, List<(string ConnectionId, string Room)> Left,
        List<(string ConnectionId, bool InCall, string Room)> Busy)
        Diff(Dictionary<string, (bool InCall, string Room)> previous, List<User> current)
    {
        var joined = current.Where(u => !previous.ContainsKey(u.ConnectionId)).ToList();
        var currIds = new HashSet<string>(current.Select(u => u.ConnectionId));
        var left = previous
            .Where(kv => !currIds.Contains(kv.Key))
            .Select(kv => (kv.Key, kv.Value.Room))
            .ToList();
        var busy = current
            .Where(u => previous.TryGetValue(u.ConnectionId, out var old) && old.InCall != u.InCall)
            .Select(u => (u.ConnectionId, u.InCall, u.Room))
            .ToList();

        return (joined, left, busy);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
