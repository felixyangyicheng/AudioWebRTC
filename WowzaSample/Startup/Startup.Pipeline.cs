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

        // S2: cookie auth + a lightweight page gate. The login page, the
        // /Error and /not-found targets, static assets and the /Hubs endpoint
        // (which answers 401 via the cookie events) are exempt; every other
        // HTML navigation requires an authenticated cookie.
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter(); // T5

        app.UseWhen(
            ctx => !ctx.Request.Path.StartsWithSegments("/login")
                && !ctx.Request.Path.StartsWithSegments("/account")   // sign-in/out POSTs
                && !ctx.Request.Path.StartsWithSegments("/health")     // T5 probe
                && !ctx.Request.Path.StartsWithSegments("/Error")
                && !ctx.Request.Path.StartsWithSegments("/not-found")
                && !ctx.Request.Path.StartsWithSegments("/Hubs")
                && !ctx.Request.Path.StartsWithSegments("/_framework")
                && !ctx.Request.Path.StartsWithSegments("/Content")
                && !ctx.Request.Path.StartsWithSegments("/lib")
                && !ctx.Request.Path.StartsWithSegments("/Scripts")
                && !ctx.Request.Path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase),
            branch => branch.UseMiddleware<RequireAuthenticationMiddleware>());

        return app;
    }
}

/// <summary>S2: redirects unauthenticated HTML requests to the login page.</summary>
internal sealed class RequireAuthenticationMiddleware
{
    private readonly RequestDelegate _next;

    public RequireAuthenticationMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext http)
        => http.User.Identity?.IsAuthenticated == true
            ? _next(http)
            : Results.Redirect("/login").ExecuteAsync(http);
}
