/// <summary>SignalR server: hub infrastructure + optional Redis backplane.</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppSignalR(this WebApplicationBuilder builder)
    {
        // SignalR: optionally attach a Redis backplane (config key "SignalR:Redis")
        // so broadcast fan-out (updateUserList / incomingCall / ...) works across
        // multiple app instances. Note: hub domain state (CallRegistry) is still
        // per-process; move it to a distributed store before scaling out writes.
        var signalr = builder.Services.AddSignalR();

        // MessagePack protocol support (perf P6): the browser bridge selects it
        // via handshake; it feature-detects and falls back to JSON if the JS
        // msgpack bundles are missing (window.appConfig.useMessagePack = false
        // disables it client-side).
        signalr.AddMessagePackProtocol();

        var redisBackplane = builder.Configuration["SignalR:Redis"];
        if (!string.IsNullOrWhiteSpace(redisBackplane))
        {
            signalr.AddStackExchangeRedis(redisBackplane);
        }

        return builder;
    }
}
