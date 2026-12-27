using Microsoft.AspNetCore.SignalR;
using StackExchange.Redis;

/// <summary>SignalR server: hub infrastructure + optional Redis backplane.</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppSignalR(this WebApplicationBuilder builder)
    {
        // SignalR: a Redis backplane (config "SignalR:Redis") fans broadcasts
        // across instances, and the Redis CallRegistry (Startup.State) shares
        // hub state itself — the app is fully multi-instance capable.
        // Perf P7: faster dead-connection detection with a tolerant client
        // timeout for mobile networks (default 30/30 s churns reconnects that
        // 15/60 s survives).
        var signalr = builder.Services.AddSignalR(o =>
        {
            o.KeepAliveInterval = TimeSpan.FromSeconds(15);
            o.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
        });

        // MessagePack protocol support (perf P6): the browser bridge selects it
        // via handshake; it feature-detects and falls back to JSON if the JS
        // msgpack bundles are missing (window.appConfig.useMessagePack = false
        // disables it client-side).
        signalr.AddMessagePackProtocol();

        // N2 + N8: per-connection token-bucket throttle + connectionId log scope
        // on every hub invocation (SignalR collects IHubFilter from DI).
        builder.Services.AddSingleton<Microsoft.AspNetCore.SignalR.IHubFilter,
            WowzaSample.Hubs.ThrottlingHubFilter>();

        var redisBackplane = builder.Configuration["SignalR:Redis"];
        if (!string.IsNullOrWhiteSpace(redisBackplane))
        {
            // ONE multiplexer for BOTH the backplane and the distributed
            // registry (they used to open two connections to the same Redis).
            // abortConnect=false => Connect never throws at startup even if
            // Redis is down; runtime faults degrade via ResilientCallRegistry (T).
            var cs = redisBackplane.Contains("abortConnect", StringComparison.OrdinalIgnoreCase)
                ? redisBackplane
                : redisBackplane.TrimEnd(',') + ",abortConnect=false";
            var mux = ConnectionMultiplexer.Connect(cs);
            builder.Services.AddSingleton<IConnectionMultiplexer>(mux);
            signalr.AddStackExchangeRedis(o =>
                o.ConnectionFactory = _ => Task.FromResult<IConnectionMultiplexer>(mux));
        }

        return builder;
    }
}
