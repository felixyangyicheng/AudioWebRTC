/// <summary>CORS: allowed browser origins for the SignalR client (dev localhost list only).</summary>
internal static partial class AppConfiguration
{
    /// <summary>Development fallback origins when Cors:AllowedOrigins is not configured.</summary>
    private static readonly string[] DevFallbackOrigins =
    [
        "https://localhost:5001",
        "http://localhost:5000",
        "https://localhost:44393",
        "http://localhost:17721",
    ];

    public static WebApplicationBuilder AddAppCors(this WebApplicationBuilder builder)
    {
        // S5: allowed origins come from configuration (appsettings / env), so
        // production domains no longer require a code change. Falls back to
        // the development localhost list when the section is absent.
        var configured = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
        var origins = configured is { Length: > 0 } ? configured : DevFallbackOrigins;

        builder.Services.AddCors(o => o.AddPolicy("CorsPolicy", b =>
        {
            b.WithOrigins(origins)
             .AllowAnyMethod()
             .AllowAnyHeader()
             .AllowCredentials();
        }));

        return builder;
    }
}
