using WowzaSample.Components.Dialogs;
using WowzaSample.Services;

/// <summary>Application state and call-orchestration services (per-circuit / per-process).</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppState(this WebApplicationBuilder builder)
    {
        // Thread-safe in-memory state for the signaling hub (users / calls / offers).
        builder.Services.AddSingleton<CallRegistry>();

        // Coalesced updateUserList fan-out (perf P2).
        builder.Services.AddSingleton<IUserListBroadcaster, UserListBroadcaster>();

        // Toast notification service (scoped per circuit)
        builder.Services.AddScoped<ToastService>();

        // Call orchestration (scoped per circuit): bridges + testable state machine
        builder.Services.AddScoped<WebRTCService>();
        builder.Services.AddScoped<SignalingService>();
        builder.Services.AddScoped<IMediaBridge>(sp => sp.GetRequiredService<WebRTCService>());
        builder.Services.AddScoped<ISignaling>(sp => sp.GetRequiredService<SignalingService>());
        builder.Services.AddScoped<CallSession>();

        return builder;
    }
}
