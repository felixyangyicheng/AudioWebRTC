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

        var redisBackplane = builder.Configuration["SignalR:Redis"];
        if (!string.IsNullOrWhiteSpace(redisBackplane))
        {
            signalr.AddStackExchangeRedis(redisBackplane);
        }

        return builder;
    }
}
