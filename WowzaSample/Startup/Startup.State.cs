using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;
using WowzaSample.Services;

/// <summary>Application state and call-orchestration services (per-circuit / per-process).</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppState(this WebApplicationBuilder builder)
    {
        // R4 i18n: server-process default (the WASM client re-sets it per
        // browser from appConfig.lang; SSR chrome uses this).
        WowzaSample.Services.UiText.Lang =
            WowzaSample.Services.UiText.Normalize(builder.Configuration["Ui:Language"]);

        // Hub state store (users / calls / offers). In-process by default;
        // when the Redis connection string (config key "SignalR:Redis") is
        // present, use the distributed registry so multiple app instances
        // share one consistent view (perf/scale P15). Compound ops in both
        // implementations are atomic.
        var redisConnection = builder.Configuration["SignalR:Redis"];
        var maxUsers = builder.Configuration.GetValue("Limits:MaxUsers", 500);
        var maxOffers = builder.Configuration.GetValue("Limits:MaxPendingOffersPerCaller", 3);
        var maxRooms = builder.Configuration.GetValue("Limits:MaxRooms", 50); // B8
        // C18: entity self-heal TTL; keep >= 60 s (3x the 20 s heartbeat, so a
        // couple of missed beats never expire a live user).
        var presenceTtl = TimeSpan.FromSeconds(Math.Clamp(
            builder.Configuration.GetValue("Limits:PresenceTtlSeconds", 120), 60, 24 * 3600));
        var maxParticipants = builder.Configuration.GetValue("Limits:MaxCallParticipants", 6); // E25

        builder.Services.AddSingleton<ICallRegistry>(sp =>
        {
            ICallRegistry raw = string.IsNullOrWhiteSpace(redisConnection)
                ? new CallRegistry(maxUsers: maxUsers, maxPendingOffersPerCaller: maxOffers, maxRooms: maxRooms,
                    maxCallParticipants: maxParticipants)
                // The shared IConnectionMultiplexer is registered by AddAppSignalR.
                : new RedisCallRegistry(sp.GetRequiredService<IConnectionMultiplexer>(),
                    maxUsers: maxUsers, maxPendingOffersPerCaller: maxOffers, maxRooms: maxRooms,
                    maxCallParticipants: maxParticipants, presenceTtl: presenceTtl);

            // T (Redis failover): retry transient backend faults with a short
            // backoff, then surface CallStateUnavailableException which the
            // hub turns into a polite decline instead of a raw IO fault.
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<ResilientCallRegistry>();
            return new ResilientCallRegistry(raw, logger);
        });

        // Coalesced updateUserList fan-out (perf P2).
        builder.Services.AddSingleton<IUserListBroadcaster, UserListBroadcaster>();

        // B12: readiness probes ride /health — Redis only when the distributed
        // registry is configured (in-proc deployments must not fail on its
        // absence); the CDR sink probes itself (disabled sink = healthy).
        var health = builder.Services.AddHealthChecks();
        if (!string.IsNullOrWhiteSpace(redisConnection))
        {
            health.AddCheck<RedisStateHealthCheck>("redis-state");
        }

        health.AddCheck<CdrHealthCheck>("cdr");

        // CDR: SQLite call records when Sqlite:Path is configured; no-op sink otherwise.
        // N1: Postgres:ConnectionString takes priority (shared across replicas).
        builder.Services.AddSingleton<ICdrWriter>(sp => CdrService.Create(
            builder.Configuration["Sqlite:Path"],
            builder.Environment.ContentRootPath,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("WowzaSample.Cdr"),
            builder.Configuration["Postgres:ConnectionString"]));

        return builder;
    }
}

/// <summary>B12: PING the shared multiplexer (registered by AddAppSignalR).</summary>
internal sealed class RedisStateHealthCheck : Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck
{
    private readonly IConnectionMultiplexer? _mux;

    public RedisStateHealthCheck(IConnectionMultiplexer? mux) => _mux = mux;

    public async Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult> CheckHealthAsync(
        Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (_mux is null)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy(
                "Redis configured but no multiplexer registered");
        }

        try
        {
            var rtt = await _mux.GetDatabase().PingAsync();
            return rtt < TimeSpan.FromSeconds(2)
                ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy(
                    $"Redis PING {rtt.TotalMilliseconds:N0} ms")
                : Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Degraded(
                    $"Redis PING {rtt.TotalMilliseconds:N0} ms");
        }
        catch (Exception ex)
        {
            return Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy("Redis unreachable", ex);
        }
    }
}

/// <summary>B12: asks the CDR sink whether it is usable.</summary>
internal sealed class CdrHealthCheck : Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck
{
    private readonly ICdrWriter _cdr;

    public CdrHealthCheck(ICdrWriter cdr) => _cdr = cdr;

    public async Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult> CheckHealthAsync(
        Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext context,
        CancellationToken cancellationToken = default)
        => await _cdr.ProbeAsync()
            ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy()
            : Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Degraded(
                "call recording sink unavailable");
}
