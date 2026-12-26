/// <summary>Blazor Web App: interactive Server (+ WebAssembly bootstrap) render modes.</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppBlazor(this WebApplicationBuilder builder)
    {
        // W4: no server-interactive components remain (Home moved to WASM, P16) —
        // only the WebAssembly interactive render mode is registered.
        builder.Services.AddRazorComponents()
            .AddInteractiveWebAssemblyComponents();

        return builder;
    }
}
