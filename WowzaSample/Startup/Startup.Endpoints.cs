using WowzaSample.Components;
using WowzaSample.Hubs;
using Microsoft.AspNetCore.Http.Connections;

/// <summary>Route mapping: SignalR hub + Blazor components.</summary>
internal static partial class AppConfiguration
{
    public static WebApplication MapAppEndpoints(this WebApplication app)
    {
        // Perf P7: WebSockets-only — the browser bridge also sets
        // skipNegotiation, so the SSE/LongPolling fallback chain is dead weight.
        app.MapHub<WebRTCHub>("/Hubs/WebRTCHub",
            o => o.Transports = HttpTransportType.WebSockets);

        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode()
            .AddInteractiveWebAssemblyRenderMode()
            // Perf P16: Home + dialogs resolve from the WebAssembly client assembly.
            .AddAdditionalAssemblies([typeof(WowzaSample.Client._Imports).Assembly]);

        return app;
    }
}
