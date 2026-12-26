using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

namespace WowzaSample.Hubs;

/// <summary>
/// N2 (per-connection rate limit) + N8 (log correlation), implemented as one
/// SignalR <see cref="IHubFilter"/> so every hub invocation is covered without
/// touching method bodies:
///
/// <list type="bullet">
/// <item>A token bucket per connection (config <c>Limits:HubMessagesPerSecond</c>
/// refill, <c>Limits:HubMessageBurst</c> capacity). Over-budget messages are
/// dropped silently (logged once per connection per minute) — a hostile or
/// buggy client flooding SendSignal/CallUser can no longer force unbounded
/// Redis Lua work + peer pushes.</item>
/// <item>An <c>ConnectionId</c> log scope so every server log line during the
/// invocation is attributable to one connection.</item>
/// </list>
/// </summary>
public sealed class ThrottlingHubFilter : IHubFilter
{
    private readonly ILogger<ThrottlingHubFilter> _logger;
    private readonly double _perSecond;
    private readonly double _burst;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new();

    public ThrottlingHubFilter(ILogger<ThrottlingHubFilter> logger,
        IConfiguration configuration)
    {
        _logger = logger;
        _perSecond = Math.Max(1, configuration.GetValue("Limits:HubMessagesPerSecond", 12));
        _burst = Math.Max(1, configuration.GetValue("Limits:HubMessageBurst", 40));
    }

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var connectionId = invocationContext.Context.ConnectionId;

        if (!TryAcquire(connectionId))
        {
            return null; // dropped: do NOT invoke the hub method
        }

        using (_logger.BeginScope(new Dictionary<string, object>
            { ["ConnectionId"] = connectionId }))
        {
            return await next(invocationContext);
        }
    }

    public Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        _buckets[context.Context.ConnectionId] = new Bucket(_burst, DateTime.UtcNow);
        return next(context);
    }

    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        _buckets.TryRemove(context.Context.ConnectionId, out _);
        return next(context, exception);
    }

    private bool TryAcquire(string connectionId)
    {
        var bucket = _buckets.GetOrAdd(connectionId, _ => new Bucket(_burst, DateTime.UtcNow));

        lock (bucket)
        {
            var now = DateTime.UtcNow;
            var refill = (now - bucket.Last).TotalSeconds * _perSecond;
            bucket.Tokens = Math.Min(_burst, bucket.Tokens + refill);
            bucket.Last = now;

            if (bucket.Tokens < 1)
            {
                // Throttle the warning itself to once a minute per connection.
                if ((now - bucket.LastWarn).TotalSeconds > 60)
                {
                    bucket.LastWarn = now;
                    _logger.LogWarning(
                        "Hub message flood from {ConnectionId} (cap {PerSecond}/s, burst {Burst})",
                        connectionId, (int)_perSecond, (int)_burst);
                }

                return false;
            }

            bucket.Tokens -= 1;
            return true;
        }
    }

    private sealed class Bucket(double tokens, DateTime last)
    {
        public double Tokens = tokens;
        public DateTime Last = last;
        public DateTime LastWarn = DateTime.MinValue;
    }
}
