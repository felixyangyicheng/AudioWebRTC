using Microsoft.Playwright;
using System.Text.Json;

using Xunit;
using Xunit.Abstractions;

namespace WowzaSample.Tests.E2E;

/// <summary>
/// T1: end-to-end call flow over the real browser stack — cookie sign-in,
/// Blazor WASM boot, CSP compliance, MessagePack SignalR bridge, hub lobby
/// updates, dial → ring → accept → in-call timer → hang up.
/// </summary>
[Collection(WebAppCollection.Name)]
[Trait("Category", "E2E")]
public class CallFlowTests
{
    private readonly WebAppFixture _app;
    private readonly ITestOutputHelper _output;
    // N4: traced contexts accumulated per test; exported in finally.
    private readonly List<IBrowserContext> _tracedContexts = [];

    public CallFlowTests(WebAppFixture app, ITestOutputHelper output)
    {
        _app = app;
        _output = output;
    }

    private static async Task<(IPlaywright Playwright, IBrowser Browser)> LaunchBrowserAsync()
    {
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
            // Fake mic + auto-grant permission prompts: getUserMedia works in CI.
            Args =
            [
                "--use-fake-ui-for-media-stream",
                "--use-fake-device-for-media-stream",
                // Chromium hides host candidates behind mDNS .local names; two
                // instances on one machine frequently cannot resolve each other
                // (ICE would never connect) — publish real loopback IPs instead.
                "--disable-features=WebRtcHideLocalIpsWithMdns",
            ],
        });
        return (playwright, browser);
    }

    /// <summary>N4: a fresh traced context per participant; the caller must stop
    /// the trace (CI uploads the file as an artifact on failure).</summary>
    private async Task<(IPage Page, IBrowserContext Context)> NewTracedPageAsync(
        IBrowser browser, string who)
    {
        var context = await browser.NewContextAsync();
        await context.Tracing.StartAsync(new()
        {
            Title = who,
            Screenshots = true,
            Snapshots = true,
            Sources = false,
        });
        return (await context.NewPageAsync(), context);
    }

    private async Task ExportTracesAsync()
    {
        if (_tracedContexts.Count == 0)
        {
            return;
        }

        var dir = Path.Combine(AppContext.BaseDirectory, "traces");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < _tracedContexts.Count; i++)
        {
            try
            {
                await _tracedContexts[i].Tracing.StopAsync(new()
                {
                    Path = Path.Combine(dir, $"e2e-{i}-{DateTime.Now:HHmmssfff}.zip"),
                });
            }
            catch
            {
                // trace export must never fail the test itself
            }
        }
    }

    private async Task<IPage> SignInAsync(IBrowser browser, string account, List<string> pageErrors)
    {
        var (page, context) = await NewTracedPageAsync(browser, account);
        _tracedContexts.Add(context);
        page.PageError += (_, e) => pageErrors.Add(e);
        page.Console += (_, msg) => _output.WriteLine($"[{account}] console: {msg.Text}");

        await page.GotoAsync(WebAppFixture.Url + "/login");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).WaitForAsync();
        await page.Locator("#username").FillAsync(account);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
        await page.WaitForURLAsync(WebAppFixture.Url + "/");

        // WASM boot completes when the interactive boundary renders the prompt.
        await page.Locator("h4", new() { HasTextString = "Welcome to WebRTC Audio Caller" })
            .WaitForAsync(new() { Timeout = 45_000 });

        return page;
    }

    private async Task JoinLobbyAsync(IPage page, string displayName, string? room = null)
    {
        await page.Locator("#name-prompt-title").WaitForAsync();
        await page.Locator("input[placeholder='Your name']").FillAsync(displayName);
        if (room is not null)
        {
            await page.Locator("#room-input").FillAsync(room);
        }
        await page.GetByRole(AriaRole.Button, new() { Name = "Join" }).ClickAsync();

        // Connected banner appears once the hub broadcast lands.
        try
        {
            await page.Locator(".connection-bar.connected").WaitForAsync(new() { Timeout = 30_000 });
        }
        catch
        {
            var barEl = await page.QuerySelectorAsync(".connection-bar");
            var bar = barEl is null
                ? "(no connection bar)"
                : await barEl.EvaluateAsync<string>("el => el.className + ' :: ' + el.textContent");
            var toasts = await page.EvaluateAsync<string>(
                "() => Array.from(document.querySelectorAll('.toast-item')).map(t => t.textContent).join(' | ')");
            _output.WriteLine($"[lobby-fail] bar: {bar}");
            _output.WriteLine($"[lobby-fail] toasts: {toasts}");
            throw;
        }
    }

    [Fact]
    public async Task TwoUsers_CompleteCallFlow()
    {
        if (!WebAppFixture.Enabled)
        {
            _output.WriteLine($"{WebAppFixture.EnvFlag}=1 not set; E2E skipped.");
            return;
        }

        var (playwright, browser) = await LaunchBrowserAsync();
        var errors = new List<string>();
        try
        {
            var alice = await SignInAsync(browser, "alice", errors);
            var bob = await SignInAsync(browser, "bob", errors);

            await JoinLobbyAsync(alice, "Alice");
            await JoinLobbyAsync(bob, "Bob");

            // Both lobbies now list the other user (hub → broadcaster → msgpack → WASM).
            await alice.Locator("button[aria-label='Call Bob']").WaitForAsync(new() { Timeout = 20_000 });
            await bob.Locator("button[aria-label='Call Alice']").WaitForAsync();

            // Alice dials Bob.
            await alice.Locator("button[aria-label='Call Bob']").ClickAsync();
            await alice.Locator("text=Calling Bob...").WaitForAsync();

            // Bob's ring dialog appears; accept it.
            await bob.Locator("div[role='dialog'][aria-label='Incoming call']")
                .WaitForAsync(new() { Timeout = 20_000 });
            await bob.GetByRole(AriaRole.Button, new() { Name = "Accept" }).ClickAsync();

            // Both sides enter the call with a running timer.
            foreach (var page in new[] { alice, bob })
            {
                await page.Locator(".connection-bar.connected").WaitForAsync();
                await page.Locator(".call-timer").WaitForAsync(new() { Timeout = 20_000 });
            }

            // C1: P2P DataChannel chat — alice types, bob receives without hub traffic.
            await alice.Locator("input[aria-label='Chat message']").FillAsync("hello bob");
            await alice.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
            try
            {
                // N7 (fixed): the line lands in the live transcript AND the
                // persisted Chat History panel — expect 2 matches.
                await bob.Locator(".chat-message .chat-body", new() { HasText = "hello bob" })
                    .First.WaitForAsync(new() { Timeout = 20_000 });
            }
            catch
            {
                async Task<string> DumpAsync(IPage p)
                {
                    var pc = await p.EvaluateAsync<string>(
                        "() => JSON.stringify(window.__pcDump ? window.__pcDump() : {})");
                    var chat = await p.EvaluateAsync<string>(
                        "() => JSON.stringify(window.__chatState || {})");
                    var toasts = string.Join("|", await p.Locator(".toast-item").AllTextContentsAsync());
                    return $"pc={pc} chat={chat} toasts=[{toasts}]";
                }

                _output.WriteLine("ALICE: " + await DumpAsync(alice));
                _output.WriteLine("BOB  : " + await DumpAsync(bob));
                throw;
            }

            // R4 E2EE: both clients negotiated the ECDH+AES-GCM chat key
            // (frames after this point are ciphertext on the wire; the UI
            // shows the lock once engaged).
            await alice.WaitForSelectorAsync(".chat-secure", new() { Timeout = 20_000 });
            await bob.WaitForSelectorAsync(".chat-secure", new() { Timeout = 20_000 });

            // N6: a quality row with a measured RTT appears once ICE is up.
            await alice.Locator(".quality-row", new() { HasText = "ms" })
                .First.WaitForAsync(new() { Timeout = 30_000 });

            // W1: Publish to Wowza — unconfigured ingest degrades with an error toast.
            await alice.GetByRole(AriaRole.Button, new() { Name = "Publish to Wowza" }).ClickAsync();
            await alice.Locator(".toast-item.error", new() { HasText = "not configured" })
                .First.WaitForAsync(new() { Timeout = 10_000 });

            // Alice hangs up; Bob's lobby frees up.
            await alice.GetByRole(AriaRole.Button, new() { Name = "Hang Up" }).ClickAsync();
            await bob.Locator("button[aria-label='Call Alice']").WaitForAsync();
            await bob.WaitForSelectorAsync("text=In Call", new() { State = WaitForSelectorState.Detached });

            // CDR: Bob reloads the lobby — the finished call appears in Recent Calls
            // (round-trips through real SQLite on the server).
            await bob.ReloadAsync();
            await bob.Locator("h4", new() { HasTextString = "Welcome to WebRTC Audio Caller" }).WaitForAsync(new() { Timeout = 45_000 });
            await bob.Locator("input[placeholder='Your name']").FillAsync("Bob");
            await bob.GetByRole(AriaRole.Button, new() { Name = "Join" }).ClickAsync();
            try
            {
                await bob.Locator(".recent-calls .recent-call", new() { HasText = "hangup" }).First
                    .WaitForAsync(new() { Timeout = 20_000 });
            }
            catch
            {
                _output.WriteLine("bob toasts: " + string.Join(" | ", await bob.Locator(".toast-item").AllTextContentsAsync()));
                _output.WriteLine("bob body-has-recent: " + (await bob.ContentAsync()).Contains("Recent Calls"));
                throw;
            }

            // WASM boot / CSP violations / msgpack failures surface as page errors.
            Assert.Empty(errors);
        }
        finally
        {
            if (errors.Count > 0)
            {
                _output.WriteLine("PAGE ERRORS: " + string.Join(" | ", errors));
            }
            await ExportTracesAsync(); // N4
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }

    [Fact]
    public async Task ThreeUsers_MeshJoinAndPartialHangup()
    {
        if (!WebAppFixture.Enabled)
        {
            _output.WriteLine($"{WebAppFixture.EnvFlag}=1 not set; E2E skipped.");
            return;
        }

        var (playwright, browser) = await LaunchBrowserAsync();
        var errors = new List<string>();
        try
        {
            var alice = await SignInAsync(browser, "alice", errors);
            var bob = await SignInAsync(browser, "bob", errors);
            var carol = await SignInAsync(browser, "carol", errors);

            await JoinLobbyAsync(alice, "Alice");
            await JoinLobbyAsync(bob, "Bob");
            await JoinLobbyAsync(carol, "Carol");

            // 1:1 first: alice ↔ bob.
            await alice.Locator("button[aria-label='Call Bob']").ClickAsync();
            await bob.Locator("div[role='dialog'][aria-label='Incoming call']").WaitForAsync(new() { Timeout = 20_000 });
            await bob.GetByRole(AriaRole.Button, new() { Name = "Accept" }).ClickAsync();
            await alice.Locator(".call-timer").WaitForAsync(new() { Timeout = 20_000 });
            await bob.Locator(".call-timer").WaitForAsync();

            // Carol dials busy Alice → MESH JOIN the alice-bob call.
            await carol.Locator("button[aria-label='Call Alice']").WaitForAsync();
            await carol.Locator("button[aria-label='Call Alice']").ClickAsync();
            await carol.Locator(".call-timer").WaitForAsync(new() { Timeout = 20_000 });

            // Existing members see Carol arrive and hold two audio lanes.
            await alice.Locator("audio[data-partner]").First.WaitForAsync(new() { Timeout = 20_000 });
            await bob.Locator("audio[data-partner]").First.WaitForAsync();
            Assert.Equal(2, await alice.Locator("audio[data-partner]").CountAsync());

            // Bob leaves: the alice↔carol leg survives.
            await bob.GetByRole(AriaRole.Button, new() { Name = "Hang Up" }).ClickAsync();
            await carol.Locator(".call-timer").WaitForAsync(new() { Timeout = 20_000 });
            Assert.Contains("Bob has hung up", await carol.TextContentAsync(".toast-container") ?? "");

            Assert.Empty(errors);
        }
        finally
        {
            if (errors.Count > 0)
            {
                _output.WriteLine("PAGE ERRORS: " + string.Join(" | ", errors));
            }
            await ExportTracesAsync(); // N4
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }

    [Fact]
    public async Task Rooms_IsolatePresence()
    {
        if (!WebAppFixture.Enabled)
        {
            _output.WriteLine($"{WebAppFixture.EnvFlag}=1 not set; E2E skipped.");
            return;
        }

        var (playwright, browser) = await LaunchBrowserAsync();
        var errors = new List<string>();
        try
        {
            var alice = await SignInAsync(browser, "alice", errors);
            var dana = await SignInAsync(browser, "dana", errors);

            await JoinLobbyAsync(alice, "Alice");
            await JoinLobbyAsync(dana, "Dana", room: "Lab");

            // Each lobby header names its own room.
            await alice.Locator("h5", new() { HasText = "Room Main" }).WaitForAsync();
            await dana.Locator("h5", new() { HasText = "Room Lab" }).WaitForAsync();

            // N9: presence is room-scoped. A lobby with ONLY the local user
            // renders "No other users online" — if the other room leaked into
            // either snapshot or delta stream, that line would be replaced by
            // the remote entry instead.
            await alice.Locator("text=No other users online").WaitForAsync(new() { Timeout = 20_000 });
            await dana.Locator("text=No other users online").WaitForAsync(new() { Timeout = 20_000 });
            await Task.Delay(2000); // broadcaster coalescing window + margin
            Assert.Equal(0, await alice.Locator("button[aria-label='Call Dana']").CountAsync());
            Assert.Equal(0, await dana.Locator("button[aria-label='Call Alice']").CountAsync());

            Assert.Empty(errors);
        }
        finally
        {
            if (errors.Count > 0)
            {
                _output.WriteLine("PAGE ERRORS: " + string.Join(" | ", errors));
            }
            await ExportTracesAsync(); // N4
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }

    [Fact]
    public async Task ChatHistory_PersistsAcrossReload()
    {
        if (!WebAppFixture.Enabled)
        {
            _output.WriteLine($"{WebAppFixture.EnvFlag}=1 not set; E2E skipped.");
            return;
        }

        var (playwright, browser) = await LaunchBrowserAsync();
        var errors = new List<string>();
        try
        {
            var alice = await SignInAsync(browser, "alice", errors);
            var bob = await SignInAsync(browser, "bob", errors);

            await JoinLobbyAsync(alice, "Alice");
            await JoinLobbyAsync(bob, "Bob");
            await alice.Locator("button[aria-label='Call Bob']").WaitForAsync(new() { Timeout = 20_000 });

            await alice.Locator("button[aria-label='Call Bob']").ClickAsync();
            await bob.Locator("div[role='dialog'][aria-label='Incoming call']").WaitForAsync(new() { Timeout = 20_000 });
            await bob.GetByRole(AriaRole.Button, new() { Name = "Accept" }).ClickAsync();
            await bob.Locator(".call-timer").WaitForAsync(new() { Timeout = 20_000 });

            await alice.Locator("input[aria-label='Chat message']").FillAsync("persist me");
            await alice.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
            await bob.Locator(".chat-message .chat-body", new() { HasText = "persist me" })
                .First.WaitForAsync(new() { Timeout = 20_000 });

            // F3 guard: hang-up used to OVERWRITE the archive with the now-empty
            // live transcript; a fresh call afterwards used to replace it too.
            await alice.GetByRole(AriaRole.Button, new() { Name = "Hang Up" }).ClickAsync();
            await bob.Locator("button[aria-label='Call Alice']").WaitForAsync(new() { Timeout = 20_000 });
            // one second of idle lobby lets the persistence flush + delta land
            await Task.Delay(1000);

            await bob.ReloadAsync();
            await bob.Locator("h4", new() { HasTextString = "Welcome to WebRTC Audio Caller" }).WaitForAsync(new() { Timeout = 45_000 });
            await bob.Locator("input[placeholder='Your name']").FillAsync("Bob");
            await bob.GetByRole(AriaRole.Button, new() { Name = "Join" }).ClickAsync();

            await bob.Locator(".chat-history .chat-body", new() { HasText = "persist me" })
                .First.WaitForAsync(new() { Timeout = 20_000 });

            Assert.Empty(errors);
        }
        finally
        {
            if (errors.Count > 0)
            {
                _output.WriteLine("PAGE ERRORS: " + string.Join(" | ", errors));
            }
            await ExportTracesAsync(); // N4
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }

    [Fact]
    public async Task LeaveLobby_AndRejoin_WorksOnTheSamePage()
    {
        if (!WebAppFixture.Enabled)
        {
            _output.WriteLine($"{WebAppFixture.EnvFlag}=1 not set; E2E skipped.");
            return;
        }

        var (playwright, browser) = await LaunchBrowserAsync();
        var errors = new List<string>();
        try
        {
            var alice = await SignInAsync(browser, "alice", errors);
            await JoinLobbyAsync(alice, "Alice");

            // E26: leave = stop the browser connection + free the mic; the
            // name prompt returns and a re-join must reconnect cleanly
            // (the bridge is restarted on the SAME dotNetRef).
            await alice.GetByRole(AriaRole.Button, new() { Name = "Leave Lobby" }).ClickAsync();
            await alice.Locator("h4", new() { HasTextString = "Welcome to WebRTC Audio Caller" })
                .WaitForAsync(new() { Timeout = 10_000 });

            // #16: while the prompt is up again, its room field offers the
            // live-room datalist fetched from GET /api/rooms (options are
            // never VISIBLE — match attached).
            await alice.WaitForSelectorAsync("datalist#room-options option",
                new() { State = WaitForSelectorState.Attached, Timeout = 20_000 });

            await alice.Locator("input[placeholder='Your name']").FillAsync("Alice");
            await alice.GetByRole(AriaRole.Button, new() { Name = "Join" }).ClickAsync();
            await alice.Locator(".connection-bar.connected").WaitForAsync(new() { Timeout = 30_000 });

            Assert.Empty(errors);
        }
        finally
        {
            if (errors.Count > 0)
            {
                _output.WriteLine("PAGE ERRORS: " + string.Join(" | ", errors));
            }
            await ExportTracesAsync(); // N4
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }

    [Fact]
    public async Task TurnRest_IssuesEphemeralCredentials()
    {
        if (!WebAppFixture.Enabled || Environment.GetEnvironmentVariable("E2E_TURN") != "1")
        {
            _output.WriteLine("E2E_TURN=1 not set (CI turn-rest leg only); skipped.");
            return;
        }

        var (playwright, browser) = await LaunchBrowserAsync();
        var errors = new List<string>();
        try
        {
            var alice = await SignInAsync(browser, "alice", errors);
            await JoinLobbyAsync(alice, "Alice");

            // N11: the signed-in page can mint RFC 9304 credentials…
            var json = await alice.EvaluateAsync<JsonElement>(
                "async () => await (await fetch('/api/turn-credentials', { credentials: 'same-origin' })).json()");
            var username = json.GetProperty("username").GetString();
            Assert.NotNull(username);
            Assert.Contains(":", username); // "<expires>:<who>"
            Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("credential").GetString()));
            Assert.True(json.GetProperty("expires").GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Assert.Contains("turn:", json.GetProperty("urls").GetString());

            Assert.Empty(errors);
        }
        finally
        {
            if (errors.Count > 0)
            {
                _output.WriteLine("PAGE ERRORS: " + string.Join(" | ", errors));
            }
            await ExportTracesAsync(); // N4
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }

    [Fact]
    public async Task ServerRestart_ClientsRecoverWithFreshSignIn()
    {
        if (!WebAppFixture.Enabled)
        {
            _output.WriteLine($"{WebAppFixture.EnvFlag}=1 not set; E2E skipped.");
            return;
        }

        var (playwright, browser) = await LaunchBrowserAsync();
        var errors = new List<string>();
        try
        {
            var alice = await SignInAsync(browser, "alice", errors);
            var bob = await SignInAsync(browser, "bob", errors);
            await JoinLobbyAsync(alice, "Alice");
            await JoinLobbyAsync(bob, "Bob");
            await alice.Locator("button[aria-label='Call Bob']").WaitForAsync(new() { Timeout = 20_000 });
            await alice.Locator("button[aria-label='Call Bob']").ClickAsync();
            await bob.Locator("div[role='dialog'][aria-label='Incoming call']").WaitForAsync(new() { Timeout = 20_000 });
            await bob.GetByRole(AriaRole.Button, new() { Name = "Accept" }).ClickAsync();
            await bob.Locator(".call-timer").WaitForAsync(new() { Timeout = 20_000 });

            // #20: deploy scenario — kill the app mid-call, bring it back.
            // Data Protection keys are process-ephemeral, so the auth cookies
            // died with the old process; a reload must land on the login page
            // and a fresh sign-in must rebuild the whole lobby.
            await _app.RestartAppAsync();
            await Task.Delay(4000); // let the WS churn settle

            foreach (var (page, who) in new[] { (alice, "alice"), (bob, "bob") })
            {
                await page.ReloadAsync();

                // Data Protection keys persist per-profile on disk, so the auth
                // cookie usually SURVIVES a local restart — the reload lands on
                // the lobby with a dead socket and the bridge's cold-reconnect
                // (or a manual re-sign-in on key rotation) rebuilds the session.
                var signIn = page.GetByRole(AriaRole.Button, new() { Name = "Sign in" });
                if (await signIn.CountAsync() > 0)
                {
                    await page.Locator("#username").FillAsync(who);
                    await signIn.ClickAsync();
                    await page.WaitForURLAsync(WebAppFixture.Url + "/");
                }

                await page.Locator("h4", new() { HasTextString = "Welcome to WebRTC Audio Caller" })
                    .WaitForAsync(new() { Timeout = 45_000 });
            }

            await JoinLobbyAsync(alice, "Alice");
            await JoinLobbyAsync(bob, "Bob");
            await alice.Locator("button[aria-label='Call Bob']").WaitForAsync(new() { Timeout = 20_000 });
            await bob.Locator("button[aria-label='Call Alice']").WaitForAsync(new() { Timeout = 20_000 });

            Assert.Empty(errors);
        }
        finally
        {
            if (errors.Count > 0)
            {
                _output.WriteLine("PAGE ERRORS: " + string.Join(" | ", errors));
            }
            await ExportTracesAsync(); // N4
            await browser.CloseAsync();
            playwright.Dispose();
        }
    }
}
