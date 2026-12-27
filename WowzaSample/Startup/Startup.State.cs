using StackExchange.Redis;
using WowzaSample.Services;

/// <summary>Application state and call-orchestration services (per-circuit / per-process).</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppState(this WebApplicationBuilder builder)
    {
        // Hub state store (users / calls / offers). In-process by default;
        // when the Redis connection string (config key "SignalR:Redis") is
        // present, use the distributed registry so multiple app instances
        // share one consistent view (perf/scale P15). Compound ops in both
        // implementations are atomic.
        var redisConnection = builder.Configuration["SignalR:Redis"];
        var maxUsers = builder.Configuration.GetValue("Limits:MaxUsers", 500);
        var maxOffers = builder.Configuration.GetValue("Limits:MaxPendingOffersPerCaller", 3);
        var maxRooms = builder.Configuration.GetValue("Limits:MaxRooms", 50); // B8
        var maxParticipants = builder.Configuration.GetValue("Limits:MaxCallParticipants", 6); // E25

        builder.Services.AddSingleton<ICallRegistry>(sp =>
        {
            ICallRegistry raw = string.IsNullOrWhiteSpace(redisConnection)
                ? new CallRegistry(maxUsers: maxUsers, maxPendingOffersPerCaller: maxOffers, maxRooms: maxRooms,
                    maxCallParticipants: maxParticipants)
                // The shared IConnectionMultiplexer is registered by AddAppSignalR.
                : new RedisCallRegistry(sp.GetRequiredService<IConnectionMultiplexer>(),
                    maxUsers: maxUsers, maxPendingOffersPerCaller: maxOffers, maxRooms: maxRooms,
                    maxCallParticipants: maxParticipants);

            // T (Redis failover): retry transient backend faults with a short
            // backoff, then surface CallStateUnavailableException which the
            // hub turns into a polite decline instead of a raw IO fault.
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<ResilientCallRegistry>();
            return new ResilientCallRegistry(raw, logger);
        });

        // Coalesced updateUserList fan-out (perf P2).
        builder.Services.AddSingleton<IUserListBroadcaster, UserListBroadcaster>();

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
