/// <summary>CORS: allowed browser origins for the SignalR client (dev localhost list only).</summary>
internal static partial class AppConfiguration
{
    public static WebApplicationBuilder AddAppCors(this WebApplicationBuilder builder)
    {
        // Cross-origin policy — restricted to localhost origins for development.
        // For production, replace with your actual domain(s).
        builder.Services.AddCors(o => o.AddPolicy("CorsPolicy", b =>
        {
            b.WithOrigins(
                "https://localhost:5001",
                "http://localhost:5000",
                "https://localhost:44393",
                "http://localhost:17721"
            )
             .AllowAnyMethod()
             .AllowAnyHeader()
             .AllowCredentials();
        }));

        return builder;
    }
}
