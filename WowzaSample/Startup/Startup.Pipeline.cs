/// <summary>HTTP middleware pipeline (perf P3: MapStaticAssets = fingerprinted
/// immutable caching + on-the-fly brotli/gzip for css/js/fonts).</summary>
internal static partial class AppConfiguration
{
    public static WebApplication UseAppPipeline(this WebApplication app)
    {
        app.MapStaticAssets();
        app.UseCors("CorsPolicy");
        app.UseAntiforgery();

        return app;
    }
}
