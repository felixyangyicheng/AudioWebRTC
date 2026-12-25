using Bunit;
using WowzaSample.Components;

using Xunit;

namespace WowzaSample.Tests.Components;

/// <summary>bUnit tests for the self-rendering CallTimer (perf P1/P13).</summary>
public class CallTimerTests : TestContext
{
    [Fact]
    public void VisibleWithStart_RendersElapsedMMSS()
    {
        var start = DateTime.UtcNow.AddSeconds(-75);
        var cut = RenderComponent<CallTimer>(p => p
            .Add(c => c.Visible, true)
            .Add(c => c.StartUtc, start));

        var text = cut.Find(".call-timer").TextContent;
        Assert.Matches(@"01:1[56]", text); // 75 s (+ scheduling tolerance)
    }

    [Fact]
    public void NotVisible_RendersNothing()
    {
        var cut = RenderComponent<CallTimer>(p => p
            .Add(c => c.Visible, false)
            .Add(c => c.StartUtc, DateTime.UtcNow));

        Assert.Empty(cut.FindAll(".call-timer"));
    }

    [Fact]
    public void NullStart_RendersNothing()
    {
        var cut = RenderComponent<CallTimer>(p => p
            .Add(c => c.Visible, true)
            .Add(c => c.StartUtc, (DateTime?)null));

        Assert.Empty(cut.FindAll(".call-timer"));
    }

    [Fact]
    public void HidingAfterCall_ClearsTimerMarkup()
    {
        var cut = RenderComponent<CallTimer>(p => p
            .Add(c => c.Visible, true)
            .Add(c => c.StartUtc, DateTime.UtcNow.AddSeconds(-5)));

        Assert.NotEmpty(cut.FindAll(".call-timer"));

        cut.SetParametersAndRender(p => p.Add(c => c.Visible, false));

        Assert.Empty(cut.FindAll(".call-timer"));
    }

    [Fact]
    public void NewStart_ResetsElapsed()
    {
        var first = DateTime.UtcNow.AddSeconds(-120);
        var cut = RenderComponent<CallTimer>(p => p
            .Add(c => c.Visible, true)
            .Add(c => c.StartUtc, first));
        Assert.Matches(@"02:0", cut.Find(".call-timer").TextContent);

        cut.SetParametersAndRender(p => p.Add(c => c.StartUtc, DateTime.UtcNow));
        Assert.Matches(@"00:0[01]", cut.Find(".call-timer").TextContent);
    }
}
