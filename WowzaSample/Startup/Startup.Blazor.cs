/// <summary>Blazor Web App: interactive Server (+ WebAssembly bootstrap) render modes.</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppBlazor(this WebApplicationBuilder builder)
    {
        // Blazor Web App with interactive server + WebAssembly components
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents()
            .AddInteractiveWebAssemblyComponents();

        return builder;
    }
}
