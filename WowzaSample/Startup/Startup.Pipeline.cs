/// <summary>HTTP middleware pipeline.</summary>
internal static partial class AppConfiguration
{
    public static WebApplication UseAppPipeline(this WebApplication app)
    {
        app.UseStaticFiles();
        app.UseCors("CorsPolicy");
        app.UseAntiforgery();

        return app;
    }
}
