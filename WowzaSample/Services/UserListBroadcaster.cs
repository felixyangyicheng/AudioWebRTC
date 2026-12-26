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
/// Coalesces user-list broadcasts: several state changes landing within
/// <see cref="CoalesceWindowMs"/> produce ONE updateUserList frame sent to all
/// clients (O(N²) fan-out amortized over bursts, e.g. Join + Answer + HangUp).
/// The snapshot is taken when the timer fires, so it always reflects the latest
/// registry state and its InCall flags.
/// </summary>
public sealed class UserListBroadcaster : IUserListBroadcaster, IDisposable
{
    private const int CoalesceWindowMs = 100;

    private readonly IHubContext<WebRTCHub, IWebRTCHub> _hubContext;
    private readonly ICallRegistry _registry;
    private readonly Lock _gate = new();
    private Timer? _timer;
    // Value baseline (connId → InCall). GetUserListSnapshot mutates shared User
    // instances, so keeping the previous List<User> would alias live state.
    private Dictionary<string, bool> _previous = [];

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
            var (joined, left, busy) = Diff(_previous, current);
            _previous = current.ToDictionary(u => u.ConnectionId, u => u.InCall);

            var clients = _hubContext.Clients.All;
            foreach (var user in joined)
            {
                // Idempotent on the client (upsert): fresh joiners may also
                // receive their own delta right after their full sync.
                await clients.userJoined(user);
            }

            foreach (var connectionId in left)
            {
                await clients.userLeft(connectionId);
            }

            foreach (var (connectionId, inCall) in busy)
            {
                await clients.userBusy(connectionId, inCall);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static (List<User> Joined, List<string> Left, List<(string ConnectionId, bool InCall)> Busy)
        Diff(Dictionary<string, bool> previous, List<User> current)
    {
        var joined = current.Where(u => !previous.ContainsKey(u.ConnectionId)).ToList();
        var currIds = new HashSet<string>(current.Select(u => u.ConnectionId));
        var left = previous.Keys.Where(id => !currIds.Contains(id)).ToList();
        var busy = current
            .Where(u => previous.TryGetValue(u.ConnectionId, out var old) && old != u.InCall)
            .Select(u => (u.ConnectionId, u.InCall))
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
