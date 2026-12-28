using Bunit;
using WowzaSample.Client.Pages;
using WowzaSample.Components.Dialogs;
using WowzaSample.Models;
using WowzaSample.Services;
using WowzaSample.Tests.Services;

using Xunit;

namespace WowzaSample.Tests.Components;

/// <summary>
/// T7: bUnit flow tests for the (client) Home page wired to a real CallSession
/// over the fake bridges — the regression net for the P16 component layout.
/// </summary>
public class HomeTests : TestContext
{
    private const string MyId = "conn-me";
    private const string PeerId = "conn-peer";

    public HomeTests()
    {
        // #16: the shell now reads appConfig.account + /api/rooms through small
        // JS helpers; these accessors are behaviorally irrelevant to the tests.
        JSInterop.Mode = Bunit.JSRuntimeMode.Loose;
    }

    private readonly FakeMedia _media = new();
    private readonly FakeSignaling _signaling = new() { MyConnectionId = MyId };

    private (IRenderedComponent<Home> Cut, CallSession Session) RenderConnectedHome()
    {
        var toast = new ToastService();
        var session = new CallSession(_media, _signaling, toast);

        Services.AddScoped(_ => session);
        Services.AddScoped(_ => toast);

        var cut = RenderComponent<Home>();

        // Drive the lobby-join the real UI performs from the name prompt.
        cut.InvokeAsync(() => session.StartAsync("/Hubs/WebRTCHub", "alice")).Wait();
        return (cut, session);
    }

    [Fact]
    public void InitialRender_ShowsUserNamePrompt()
    {
        Services.AddScoped(_ => new CallSession(_media, _signaling, new ToastService()));
        Services.AddScoped(_ => new ToastService());

        var cut = RenderComponent<Home>();

        Assert.Contains("Welcome to WebRTC Audio Caller", cut.Markup);
        Assert.Contains("Please enter your name to join", cut.Markup);
    }

    [Fact]
    public async Task AfterStart_UserListFromHubRenders()
    {
        var (cut, session) = RenderConnectedHome();
        await using (session)
        {
            await cut.InvokeAsync(() => _signaling.RaiseUsers(
            [
                new User { Username = "me", ConnectionId = MyId },
                new User { Username = "Bob", ConnectionId = PeerId, InCall = true },
            ]));

            Assert.Contains("Bob", cut.Markup);
            Assert.Contains("In Call", cut.Markup);
            Assert.Contains("Online Users", cut.Markup);
        }
    }

    [Fact]
    public async Task ClickingPeerButton_StartsTheCall()
    {
        var (cut, session) = RenderConnectedHome();
        await using (session)
        {
            await cut.InvokeAsync(() => _signaling.RaiseUsers(
            [
                new User { Username = "me", ConnectionId = MyId },
                new User { Username = "Bob", ConnectionId = PeerId },
            ]));

            // bUnit 1.40 + AngleSharp 1.5 broke collection indexers
            // (IHtmlCollection<T>.get_Item); query by aria-label instead.
            var me = cut.Find("button.user-item-btn[aria-label='Call me']");
            Assert.NotNull(me.GetAttribute("disabled"));

            var bob = cut.Find("button.user-item-btn[aria-label='Call Bob']");
            bob.Click();

            Assert.Contains($"CallUser:{PeerId}", _signaling.Calls);
            Assert.Contains("Calling Bob...", cut.Markup);
        }
    }

    [Fact]
    public async Task IncomingCall_OpensAcceptDeclineDialog()
    {
        var (cut, session) = RenderConnectedHome();
        await using (session)
        {
            await cut.InvokeAsync(() => _signaling.RaiseIncoming(
                new User { Username = "Bob", ConnectionId = PeerId }));

            Assert.Contains("Incoming Call", cut.Markup);
            Assert.Contains("Bob", cut.Markup);
            Assert.Contains("ringtone", _media.Calls);
            Assert.Contains(_media.Calls, c => c.StartsWith("title:📞"));
        }
    }

    [Fact]
    public async Task IncomingCall_EscKeyDeclinesAndClosesDialog()
    {
        var (cut, session) = RenderConnectedHome();
        await using (session)
        {
            await cut.InvokeAsync(() => _signaling.RaiseIncoming(
                new User { Username = "Bob", ConnectionId = PeerId }));

            // A1: keyboard path — Escape on the dialog declines the call.
            cut.Find("div[aria-label='Incoming call'] button.btn-success")
               .KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });

            Assert.Contains($"AnswerCall:False:{PeerId}", _signaling.Calls);
            Assert.DoesNotContain("Incoming Call", cut.Markup);
        }
    }

    [Fact]
    public async Task MeshJoin_RendersOneAudioLanePerPartner()
    {
        var (cut, session) = RenderConnectedHome();
        await using (session)
        {
            // 1:1 established first (impolite side: we dialed).
            await cut.InvokeAsync(() => _signaling.RaiseAccepted(
                new User { Username = "Bob", ConnectionId = PeerId }));
            Assert.Single(cut.FindAll("audio[data-partner]"));

            // M2: Carol joins OUR call → a second partner lane appears.
            await cut.InvokeAsync(() => _signaling.RaiseCallJoined(
                new User { Username = "Carol", ConnectionId = "conn-carl" }));

            Assert.Equal(2, cut.FindAll("audio[data-partner]").Count);
            Assert.Contains("peer:conn-carl:True", _media.Calls); // polite vs the joiner
            Assert.Contains("Carol", cut.Markup);
        }
    }
}
