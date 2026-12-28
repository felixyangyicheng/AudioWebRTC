using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Mvc.Testing;

using Xunit;

namespace WowzaSample.Tests.Integration;

/// <summary>
/// C13: the REAL app pipeline in-process (no browser): login gate + returnUrl,
/// antiforgery cookie login flow, hub [Authorize] 401, CSP pinning, /health,
/// and the auth-gated window.appConfig rendering.
/// </summary>
public sealed class AppFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Sqlite:Path", ""); // CDR no-op sink: no file writes from tests
        base.ConfigureWebHost(builder);
    }
}

public class WebApiTests : IClassFixture<AppFactory>
{
    private readonly AppFactory _factory;

    public WebApiTests(AppFactory factory) => _factory = factory;

    private HttpClient NoRedirect =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task AnonymousRoot_RedirectsToLoginCarryingReturnUrl()
    {
        var res = await NoRedirect.GetAsync("/");

        Assert.Equal(System.Net.HttpStatusCode.Found, res.StatusCode);
        Assert.StartsWith("/login?returnUrl=", res.Headers.Location!.ToString());
    }

    [Fact]
    public async Task LoginPage_HasAntiforgery_AndBlankTurnCredsForAnonymous()
    {
        var client = _factory.CreateClient();
        var html = await client.GetStringAsync("/login");

        Assert.Contains("__RequestVerificationToken", html);
        // appConfig is visible (layout) but the credential fields are auth-gated.
        Assert.Contains("""turnServer: {"urls":"","username":"","credential":""}""", html);
    }

    [Fact]
    public async Task Health_IsAnonymous200_WithChecksGreen()
    {
        var res = await NoRedirect.GetAsync("/health");

        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        // B12: the body is a real report now — CDR sink (disabled in tests = OK)
        Assert.Equal("Healthy", (await res.Content.ReadAsStringAsync()).Trim());
    }

    [Fact]
    public async Task Csp_PinsWebSockets_AndRunsAppConfigOnANonce()
    {
        var res = await NoRedirect.GetAsync("/login");
        var csp = res.Headers.GetValues("Content-Security-Policy").Single();
        var html = await res.Content.ReadAsStringAsync();

        Assert.Contains("connect-src 'self' ws://", csp);
        Assert.DoesNotContain("ws: wss:", csp); // bare scheme wildcards re-opened exfiltration

        // #8: scripts are nonce-gated, not unsafe-inline; the shell's inline
        // appConfig block must carry the SAME nonce the header declares.
        var headerNonce = System.Text.RegularExpressions.Regex
            .Match(csp, "nonce-([A-Za-z0-9+/=]+)").Groups[1].Value;
        Assert.NotEmpty(headerNonce);
        Assert.DoesNotContain("script-src 'self' 'wasm-unsafe-eval' 'unsafe-inline'", csp);
        // the appConfig inline block (first <script> in the doc is blazor.web.js)
        var cfgIdx = html.IndexOf("window.appConfig", StringComparison.Ordinal);
        Assert.True(cfgIdx > 0, "appConfig block missing");
        var tagStart = html.LastIndexOf("<script", cfgIdx, StringComparison.Ordinal);
        var tag = html[tagStart..html.IndexOf('>', tagStart, StringComparison.Ordinal)];
        Assert.Contains($"nonce=\"{headerNonce}\"", tag);

        // #6: capability and referrer headers ship on every response.
        Assert.Equal(
            "camera=(), microphone=(self), display-capture=(self), autoplay=(self), geolocation=(), fullscreen=(self)",
            string.Join(",", res.Headers.GetValues("Permissions-Policy")));
        Assert.Equal("same-origin", string.Join(",", res.Headers.GetValues("Referrer-Policy")));

        // R4: origin-isolation trio (all assets here are same-origin/data:)
        Assert.Equal("same-origin", string.Join(",", res.Headers.GetValues("Cross-Origin-Opener-Policy")));
        Assert.Equal("require-corp", string.Join(",", res.Headers.GetValues("Cross-Origin-Embedder-Policy")));
        Assert.Equal("same-origin", string.Join(",", res.Headers.GetValues("Cross-Origin-Resource-Policy")));
    }

    [Fact]
    public async Task HubEndpoint_Anonymous_Answers401_NotLoginRedirect()
    {
        // S2: an anonymous request into /Hubs must get a 401 from the cookie
        // events (XHR/WS clients cannot follow a 302 to an HTML login page).
        // GET keeps antiforgery out of the picture; authz fires either way.
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var res = await client.GetAsync("/Hubs/WebRTCHub/negotiate?negotiateVersion=1");

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task LoginFlow_AntiforgeryPost_HonorsReturnUrl_AndUnlocksTheLobby()
    {
        var client = NoRedirect;

        var login = await client.GetAsync("/login");
        var html = await login.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);

        var post = await client.PostAsync("/account/login?returnUrl=%2F",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "tester",
                ["__RequestVerificationToken"] = token,
            }));

        Assert.Equal(System.Net.HttpStatusCode.Found, post.StatusCode);
        Assert.Equal("/", post.Headers.Location!.ToString());

        var home = await client.GetAsync("/");
        Assert.Equal(System.Net.HttpStatusCode.OK, home.StatusCode);
        var body = await home.Content.ReadAsStringAsync();
        Assert.Contains("Signed in as", body); // server-rendered identity from the cookie

        // #16: room discovery API feeds the join prompt's datalist
        var rooms = await client.GetStringAsync("/api/rooms");
        Assert.Contains("Main", rooms);
    }

    [Fact]
    public async Task LoginPost_WithoutAntiforgery_IsRejected()
    {
        var post = await NoRedirect.PostAsync("/account/login",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = "forged" }));

        Assert.Equal(System.Net.HttpStatusCode.Found, post.StatusCode);
        Assert.Equal("/login", post.Headers.Location!.ToString());
    }
}
