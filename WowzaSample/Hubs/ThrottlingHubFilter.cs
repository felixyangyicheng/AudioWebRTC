using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http.Connections.Features;
using System.Text.Json;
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
internal sealed class ThrottlingHubFilter : IHubFilter
{
    private readonly ILogger<ThrottlingHubFilter> _logger;
    private readonly double _perSecond;
    private readonly double _burst;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new();

    // #9: per-IP NEW-connection budget (message flood was capped; connection
    // churn — reload storms, hostile scripts — was not). Simple minute window.
    private readonly int _connPerMinute;
    private readonly ConcurrentDictionary<string, (int Count, DateTime Window)> _connWindows = new();

    public ThrottlingHubFilter(ILogger<ThrottlingHubFilter> logger,
        IConfiguration configuration)
    {
        _logger = logger;
        _perSecond = Math.Max(1, configuration.GetValue("Limits:HubMessagesPerSecond", 12));
        _burst = Math.Max(1, configuration.GetValue("Limits:HubMessageBurst", 40));
        _connPerMinute = Math.Max(1, configuration.GetValue("Limits:NewConnectionsPerMinutePerIp", 30));
    }

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var connectionId = invocationContext.Context.ConnectionId;

        // FIX: dropping a candidate or a Touch degrades gracefully (ICE restart,
        // TTL headroom), but a DROPPED SDP offer/answer deadlocks that mesh leg
        // forever — nothing ever retransmits it under perfect negotiation.
        // Over-budget SDP frames are therefore rescued and still relayed.
        if (!TryAcquire(connectionId) && !IsSdpSignal(invocationContext))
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

        // #9: cap brand-new connections per remote IP per minute. Non-HTTP
        // hosts (fakes without an HttpContext item) skip the limiter.
        var ip = TryResolveRemoteIp(context.Context);
        if (ip is not null)
        {
            var now = DateTime.UtcNow;
            var entry = _connWindows.AddOrUpdate(
                ip,
                _ => (1, now),
                (_, old) => now - old.Window > TimeSpan.FromMinutes(1) ? (1, now) : (old.Count + 1, old.Window));

            if (entry.Count > _connPerMinute)
            {
                _logger.LogWarning("Connection rate exceeded from {Ip} ({Count}/min)", ip, entry.Count);
                throw new HubException("Too many new connections — retry shortly.");
            }
        }

        return next(context);
    }

    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        _buckets.TryRemove(context.Context.ConnectionId, out _);
        return next(context, exception);
    }

    /// <summary>GetHttpContext() throws/NREs outside a real web host — treat
    /// any failure as "no IP" (limiter off for that connection).</summary>
    private static string? TryResolveRemoteIp(HubCallerContext ctx)
    {
        try
        {
            // real host: the hub context carries the request's feature (the
            // GetHttpContext() extension reads it); feature-less fakes → null.
            return ctx.Features.Get<IHttpContextFeature>()?.HttpContext?.Connection
                .RemoteIpAddress?.ToString();
        }
        catch
        {
            return null;
        }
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

    /// <summary>True when the throttled invocation is a SendSignal carrying an
    /// SDP frame ({"type":…,"sdp":…}) rather than an ICE candidate.</summary>
    private static bool IsSdpSignal(HubInvocationContext ctx)
    {
        if (ctx.HubMethodName != nameof(WebRTCHub.SendSignal))
        {
            return false;
        }

        if (ctx.HubMethodArguments is not { Count: >= 1 } || ctx.HubMethodArguments[0] is not string signal)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(signal);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("type", out _)
                && doc.RootElement.TryGetProperty("sdp", out _);
        }
        catch (JsonException)
        {
            return false; // not JSON at all — treat as droppable
        }
    }

    private sealed class Bucket(double tokens, DateTime last)
    {
        public double Tokens = tokens;
        public DateTime Last = last;
        public DateTime LastWarn = DateTime.MinValue;
    }
}
