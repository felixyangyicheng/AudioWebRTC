/// <summary>HTTP middleware pipeline (perf P3: MapStaticAssets = fingerprinted
/// immutable caching + on-the-fly brotli/gzip for css/js/fonts;
/// S4/E5: HTTPS redirect, HSTS outside dev, exception + status-code pages).</summary>
internal static partial class AppConfiguration
{
    public static WebApplication UseAppPipeline(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment())
        {
            // S4: never leak stack traces in production...
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
            // ...and pin HTTPS for returning visitors.
            app.UseHsts();
        }

        // S4: unknown paths re-execute onto the NotFound page (status stays 404).
        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.UseHttpsRedirection();

        app.MapStaticAssets();
        app.UseCors("CorsPolicy");
        app.UseAntiforgery();

        return app;
    }
}
