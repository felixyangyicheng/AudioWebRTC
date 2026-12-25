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
        if (!string.IsNullOrWhiteSpace(redisConnection))
        {
            builder.Services.AddSingleton<ICallRegistry>(_ => new RedisCallRegistry(redisConnection));
        }
        else
        {
            builder.Services.AddSingleton<ICallRegistry, CallRegistry>();
        }

        // Coalesced updateUserList fan-out (perf P2).
        builder.Services.AddSingleton<IUserListBroadcaster, UserListBroadcaster>();

        return builder;
    }
}
