using WowzaSample.Models;
using Microsoft.Extensions.Logging;

namespace WowzaSample.Services;

/// <summary>Backend state (e.g. Redis) is unreachable after retries.</summary>
internal sealed class CallStateUnavailableException : Exception
{
    public CallStateUnavailableException(Exception inner)
        : base("Call-state backend is temporarily unavailable.", inner)
    {
    }
}

/// <summary>
/// Resilience decorator (T: Redis failover): retries transient backend faults
/// with a short backoff, then surfaces a single domain-specific exception the
/// hub can turn into a polite decline — instead of faulting every SignalR
/// invocation with raw Redis/IO errors.
/// </summary>
/// <remarks>FIX: DI disposes THIS decorator (it is the registered
/// <see cref="ICallRegistry"/>), so it must forward disposal to the inner
/// store — RedisCallRegistry's multiplexer shutdown used to never run.</remarks>
internal sealed class ResilientCallRegistry : ICallRegistry, IAsyncDisposable
{
    private const int MaxAttempts = 3;

    // Delay applied BEFORE attempts 2 and 3 (the entry for a first try never
    // exists: cleanup of the formerly unused leading TimeSpan.Zero).
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(300),
    ];

    private readonly ICallRegistry _inner;
    private readonly ILogger<ResilientCallRegistry> _logger;

    public ResilientCallRegistry(ICallRegistry inner, ILogger<ResilientCallRegistry> logger)
    {
        _inner = inner;
        _logger = logger;
    }

    public async ValueTask<T> InvokeAsync<T>(string operation, Func<ValueTask<T>> op)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (attempt > 1)
            {
                await Task.Delay(Backoff[Math.Min(attempt - 2, Backoff.Length - 1)]);
            }

            try
            {
                return await op();
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < MaxAttempts)
            {
                _logger.LogWarning(
                    "Call-state {Operation} failed (attempt {Attempt}/{Max}): {Message}",
                    operation, attempt, MaxAttempts, ex.Message);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                _logger.LogError(ex, "Call-state {Operation} unavailable after {Max} attempts", operation, MaxAttempts);
                throw new CallStateUnavailableException(ex);
            }
        }
    }

    private static bool IsTransient(Exception ex)
        => ex is TimeoutException
            or OperationCanceledException
            or StackExchange.Redis.RedisConnectionException
            || (ex as StackExchange.Redis.RedisException)?.InnerException is TimeoutException;

    private async ValueTask GuardVoid(string operation, Func<ValueTask> op)
    {
        await InvokeAsync(operation, async () =>
        {
            await op();
            return true;
        });
    }

    // ── ICallRegistry surface, each op guarded ──

    public ValueTask<bool> TryAddUserAsync(User user)
        => InvokeAsync(nameof(TryAddUserAsync), () => _inner.TryAddUserAsync(user));
    public ValueTask RemoveUserAsync(string connectionId)
        => GuardVoid(nameof(RemoveUserAsync), () => _inner.RemoveUserAsync(connectionId));
    public ValueTask<User?> FindUserAsync(string connectionId)
        => InvokeAsync(nameof(FindUserAsync), () => _inner.FindUserAsync(connectionId));
    public ValueTask<List<User>> GetUserListSnapshotAsync(string? room = null)
        => InvokeAsync(nameof(GetUserListSnapshotAsync), () => _inner.GetUserListSnapshotAsync(room));
    public ValueTask<bool> IsInCallAsync(string connectionId)
        => InvokeAsync(nameof(IsInCallAsync), () => _inner.IsInCallAsync(connectionId));
    public ValueTask<bool> AreInSameCallAsync(string a, string b)
        => InvokeAsync(nameof(AreInSameCallAsync), () => _inner.AreInSameCallAsync(a, b));
    public ValueTask<User?> RelayCheckAsync(string senderConnectionId, string targetConnectionId)
        => InvokeAsync(nameof(RelayCheckAsync), () => _inner.RelayCheckAsync(senderConnectionId, targetConnectionId));
    public ValueTask<bool> TryAddOfferAsync(User caller, User callee)
        => InvokeAsync(nameof(TryAddOfferAsync), () => _inner.TryAddOfferAsync(caller, callee));
    public ValueTask<int> RemoveOfferAsync(string callerId, string calleeId)
        => InvokeAsync(nameof(RemoveOfferAsync), () => _inner.RemoveOfferAsync(callerId, calleeId));
    public ValueTask<int> RemoveOffersByCallerAsync(string callerId)
        => InvokeAsync(nameof(RemoveOffersByCallerAsync), () => _inner.RemoveOffersByCallerAsync(callerId));
    public ValueTask<bool> TryStartCallAsync(User userA, User userB)
        => InvokeAsync(nameof(TryStartCallAsync), () => _inner.TryStartCallAsync(userA, userB));
    public ValueTask<List<User>?> JoinCallAsync(User joiner, string existingMemberId)
        => InvokeAsync(nameof(JoinCallAsync), () => _inner.JoinCallAsync(joiner, existingMemberId));
    public ValueTask<LeaveOutcome> LeaveCallAsync(string connectionId)
        => InvokeAsync(nameof(LeaveCallAsync), () => _inner.LeaveCallAsync(connectionId));
    public ValueTask TouchAsync(string connectionId)
        => GuardVoid(nameof(TouchAsync), () => _inner.TouchAsync(connectionId));

    public ValueTask<List<User>> SnapshotUsersAsync()
        => InvokeAsync(nameof(SnapshotUsersAsync), () => _inner.SnapshotUsersAsync());
    public ValueTask<List<UserCall>> SnapshotCallsAsync()
        => InvokeAsync(nameof(SnapshotCallsAsync), () => _inner.SnapshotCallsAsync());
    public ValueTask<List<CallOffer>> SnapshotOffersAsync()
        => InvokeAsync(nameof(SnapshotOffersAsync), () => _inner.SnapshotOffersAsync());

    public async ValueTask DisposeAsync()
    {
        if (_inner is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
        else
        {
            (_inner as IDisposable)?.Dispose();
        }
    }
}
