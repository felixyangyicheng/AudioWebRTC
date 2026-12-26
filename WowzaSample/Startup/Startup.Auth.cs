using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

/// <summary>S2: cookie authentication for the hub and the interactive app.</summary>
internal static partial class AppConfiguration
{
    public const string AuthScheme = CookieAuthenticationDefaults.AuthenticationScheme;

    public static WebApplicationBuilder AddAppAuth(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpContextAccessor();

        builder.Services
            .AddAuthentication(AuthScheme)
            .AddCookie(o =>
            {
                o.LoginPath = "/login";
                o.ExpireTimeSpan = TimeSpan.FromDays(7);
                o.SlidingExpiration = true;
                o.Cookie.Name = "webrtc-demo-auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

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

            // ClaimsIdentity(claims, scheme) keeps the default ClaimTypes.Name
            // mapping so Identity.Name resolves; passing "name" as nameType
            // here previously produced an empty display name.
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, username)], AuthScheme);
            await http.SignInAsync(AuthScheme, new ClaimsPrincipal(identity),
                new AuthenticationProperties { IsPersistent = true });

            return Results.Redirect("/");
        }).AllowAnonymous();

        app.MapPost("/account/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(AuthScheme);
            return Results.Redirect("/login");
        }).AllowAnonymous();

        return app;
    }
}
