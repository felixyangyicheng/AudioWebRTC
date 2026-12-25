using Microsoft.AspNetCore.SignalR;
using WowzaSample.Hubs;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Requests a user-list broadcast. Cheap and non-blocking: hub methods call
/// this instead of awaiting a full-list send per event (perf P2).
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
            await _hubContext.Clients.All.updateUserList(await _registry.GetUserListSnapshotAsync());
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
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
