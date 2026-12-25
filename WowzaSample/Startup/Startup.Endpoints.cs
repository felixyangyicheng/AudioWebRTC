using WowzaSample.Components;
using WowzaSample.Hubs;

/// <summary>Route mapping: SignalR hub + Blazor components.</summary>
internal static partial class AppConfiguration
{
    public static WebApplication MapAppEndpoints(this WebApplication app)
    {
        app.MapHub<WebRTCHub>("/Hubs/WebRTCHub");

        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode()
            .AddInteractiveWebAssemblyRenderMode();

        return app;
    }
}
