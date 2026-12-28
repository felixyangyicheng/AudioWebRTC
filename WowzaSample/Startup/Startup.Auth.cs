using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using WowzaSample.Hubs;
using WowzaSample.Services;

/// <summary>S2: cookie authentication for the hub and the interactive app (T5: + rate limit, antiforgery on logout, health check).</summary>
internal static partial class AppConfiguration
{
    public const string AuthScheme = CookieAuthenticationDefaults.AuthenticationScheme;

    public static WebApplicationBuilder AddAppAuth(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHealthChecks(); // T5: /health for LB/probes

        // T5: cap sign-in attempts per client (demo-name guessing / brute force).
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddFixedWindowLimiter("login", opt =>
            {
                opt.PermitLimit = 10;
                opt.Window = TimeSpan.FromMinutes(1);
                opt.QueueLimit = 0;
            });
        });

        builder.Services
            .AddAuthentication(AuthScheme)
            .AddCookie(o =>
            {
                o.LoginPath = "/login";
                o.ExpireTimeSpan = TimeSpan.FromDays(7);
                o.SlidingExpiration = true;
                o.Cookie.Name = "webrtc-demo-auth";
                o.Cookie.HttpOnly = true;
                // #7: SameSite is a DEPLOYMENT property. The app is same-origin
                // (page + hub + WS all share the host) where Lax is correct and
                // the default. Only a split-origin deployment needs None — and
                // browsers then REQUIRE Secure (enforced below). Cross-site
                // WebSockets do NOT carry Lax cookies, so None is mandatory
                // there; see README "SignalR scale-out / hosting".
                var sameSite = Enum.TryParse<SameSiteMode>(
                    builder.Configuration["Auth:CookieSameSite"], ignoreCase: true, out var configuredMode)
                    ? configuredMode
                    : SameSiteMode.Lax;
                o.Cookie.SameSite = sameSite;
                o.Cookie.SecurePolicy = sameSite == SameSiteMode.None
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;

                // S2: the SignalR hub negotiation is an XHR — a 302 to an HTML
                // login page would just break the handshake; answer 401 instead.
                o.Events.OnRedirectToLogin = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/Hubs"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }

                    ctx.Response.Redirect(ctx.RedirectUri);
                    return Task.CompletedTask;
                };
            });

        builder.Services.AddAuthorization();
        return builder;
    }

    public static WebApplication MapAuthEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/health").AllowAnonymous(); // T5

        // NOTE: the sign-in/out POST endpoints live under /account/* to avoid
        // an ambiguous match with the /login component route.
        app.MapPost("/account/login", async (HttpContext http) =>
        {
            var antiforgery = http.RequestServices.GetRequiredService<IAntiforgery>();
            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.Redirect("/login");
            }

            var username = (http.Request.Form["username"].ToString() ?? "").Trim();
            if (username.Length is 0 or > 32)
            {
                return Results.Redirect("/login");
            }

            // N11: when Auth:Password is configured (user-secrets!), sign-in also
            // requires the shared secret; unset keeps the zero-friction demo flow.
            var requiredPassword = http.RequestServices
                .GetRequiredService<IConfiguration>()["Auth:Password"];
            if (!AuthPolicy.PasswordOk(requiredPassword, http.Request.Form["password"].ToString()))
            {
                return Results.Redirect("/login");
            }

            // ClaimsIdentity(claims, scheme) keeps the default ClaimTypes.Name
            // mapping so Identity.Name resolves; passing "name" as nameType
            // here previously produced an empty display name.
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, username)], AuthScheme);
            await http.SignInAsync(AuthScheme, new ClaimsPrincipal(identity),
                new AuthenticationProperties { IsPersistent = true });

            // FIX: honor a local returnUrl captured by the login gate.
            var returnUrl = http.Request.Query["returnUrl"].ToString();
            var target = returnUrl.Length > 0 && returnUrl.StartsWith('/')
                && !returnUrl.StartsWith("//", StringComparison.Ordinal)
                && !returnUrl.StartsWith("/account", StringComparison.OrdinalIgnoreCase)
                ? returnUrl
                : "/";
            return Results.Redirect(target);
        }).AllowAnonymous().RequireRateLimiting("login");

        app.MapPost("/account/logout", async (HttpContext http) =>
        {
            // T5: state-changing POST must carry the antiforgery pair token.
            var antiforgery = http.RequestServices.GetRequiredService<IAntiforgery>();
            if (!await antiforgery.IsRequestValidAsync(http))
            {
                return Results.Redirect("/");
            }

            await http.SignOutAsync(AuthScheme);
            return Results.Redirect("/login");
        }).AllowAnonymous().RequireRateLimiting("login"); // FIX: logout was never rate limited

        // N11: TURN REST API — ephemeral HMAC credentials (RFC 9304 aezt).
        app.MapGet("/api/turn-credentials", (HttpContext http) =>
        {
            var apiKey = http.RequestServices
                .GetRequiredService<IConfiguration>()["Turn:ApiKey"];
            if (!TurnCredentialService.Enabled(apiKey))
            {
                return Results.NotFound();
            }

            var ttl = TimeSpan.FromMinutes(Math.Clamp(
                http.RequestServices.GetRequiredService<IConfiguration>()
                    .GetValue("Turn:TtlMinutes", 30), 1, 720));
            var who = http.User.Identity?.Name ?? "anon";
            var (tu, cred, exp) = TurnCredentialService.Generate(apiKey!, who, ttl);

            return Results.Json(new
            {
                urls = http.RequestServices.GetRequiredService<IConfiguration>()["Turn:Urls"],
                username = tu,
                credential = cred,
                expires = exp,
            });
        }).RequireAuthorization();

        // #16: room discovery for the join prompt (the datalist stays a hint —
        // free text remains the source of truth). Authenticated like the hub.
        app.MapGet("/api/rooms", async (WowzaSample.Services.ICallRegistry registry) =>
        {
            var users = await registry.SnapshotUsersAsync();
            var rooms = users.Select(u => u.Room)
                .Append(WebRTCHub.DefaultRoom)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList();
            return Results.Json(rooms);
        }).RequireAuthorization();

        return app;
    }
}
