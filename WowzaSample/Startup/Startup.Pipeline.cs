/// <summary>HTTP middleware pipeline (perf P3: MapStaticAssets = fingerprinted
/// immutable caching + on-the-fly brotli/gzip for css/js/fonts;
/// S4/E5: HTTPS redirect, HSTS outside dev, exception + status-code pages).</summary>
internal static partial class AppConfiguration
{
    public static WebApplication UseAppPipeline(this WebApplication app)
    {
        // T6: baseline CSP. 'unsafe-inline' is required by the inline appConfig
        // script + per-component inline style attributes; 'wasm-unsafe-eval'
        // lets the .NET WebAssembly runtime instantiate its module (no eval).
        // FIX: connect-src used bare ws:/wss: (ANY host) — the hub connects to
        // the serving origin, so the WebSocket sources are now pinned to the
        // request host per response (scheme-flexible without re-opening the
        // exfiltration hole). Same-origin fetches (turn-credentials, antiforgery)
        // ride on 'self'; W1 adds the configured Wowza WHIP ingest origin.
        var ingestOrigin = IngestOrigin(app.Configuration["Wowza:IngestUrl"]);

        // #6: capability + referrer policy ride the same per-request middleware.
        // Permissions-Policy states what the app does NOT use (camera!) and
        // scopes what it does (mic / display-capture / autoplay to this origin —
        // autoplay is needed for the ringing audio/video lanes).
        const string PermissionsPolicy =
            "camera=(), microphone=(self), display-capture=(self), autoplay=(self), geolocation=(), fullscreen=(self)";

        app.Use(async (http, next) =>
        {
            var host = http.Request.Host.ToString();

            // #8: the one inline script in the shell (window.appConfig, rendered
            // by MainLayout) runs under a per-request NONCE instead of blanket
            // 'unsafe-inline' for scripts — a injected <script> now needs either
            // the nonce or an exact hash to execute. MainLayout reads the nonce
            // from HttpContext.Items.
            // hex (not base64): Razor attribute-encodes '+' ('&#x2B;'), which
            // browsers decode back but naive CSP audits trip over. 128-bit hex
            // nonce is HTML/CSP/attribute safe everywhere.
            var nonce = Convert.ToHexString(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            http.Items["csp-nonce"] = nonce;

            http.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; " +
                $"script-src 'self' 'wasm-unsafe-eval' 'nonce-{nonce}'; " +
                "style-src 'self' 'unsafe-inline'; " +
                "img-src 'self' data:; " +
                "font-src 'self' data:; " +
                $"connect-src 'self' ws://{host} wss://{host}{ingestOrigin}; " +
                "frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
            http.Response.Headers["Permissions-Policy"] = PermissionsPolicy; // #6
            http.Response.Headers["Referrer-Policy"] = "same-origin";        // #6
            // R4-COOP/COEP: isolate the document (window.open/opener) and make
            // the browser ENFORCE the CSP's cross-origin rules (COEP
            // require-corp: every subresource must be same-origin or opted in —
            // this app loads only same-origin + data: assets, so it is free
            // isolation; .NET WASM even upgrades to crossOriginIsolated).
            http.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
            http.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
            http.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            await next();
        });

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
            // FIX: carry the intended destination (path+query) so sign-in returns
            // the visitor where they were headed instead of always "/".
            : Results.Redirect($"/login?returnUrl={Uri.EscapeDataString(http.Request.Path + http.Request.QueryString)}")
                .ExecuteAsync(http);
}

internal static partial class AppConfiguration
{
    /// <summary>W1: derive the ingest scheme://host allow-token from the configured URL.</summary>
    private static string IngestOrigin(string? ingestUrl)
        => Uri.TryCreate(ingestUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? $" {uri.Scheme}://{uri.Authority}"
            : string.Empty;
}
