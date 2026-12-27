using Bunit;
using WowzaSample.Client.Components;

using Xunit;

namespace WowzaSample.Tests.Components;

/// <summary>bUnit tests for the self-rendering CallTimer (perf P1/P13).</summary>
public class CallTimerTests : TestContext
{
    /// <summary>Parses mm:ss markup into total seconds (scheduling-tolerant assertions).</summary>
    private static int ParseSeconds(string mmss)
    {
        var parts = mmss.Split(':');
        return parts.Length switch
        {
            3 => int.Parse(parts[0]) * 3600 + int.Parse(parts[1]) * 60 + int.Parse(parts[2]),
            _ => int.Parse(parts[0]) * 60 + int.Parse(parts[1]),
        };
    }

    [Fact]
    public void PastOneHour_RendersHColonMMSS_InsteadOfWrapping()
    {
        var start = DateTime.UtcNow.AddMinutes(-70);
        var cut = RenderComponent<CallTimer>(p => p
            .Add(c => c.Visible, true)
            .Add(c => c.StartUtc, start));

        var text = cut.Find(".call-timer").TextContent;
        Assert.Matches(@"\d{1,2}:\d{2}:\d{2}", text); // FIX: was mm:ss only -> wrapped to 10:00
        Assert.InRange(ParseSeconds(text), 4200, 4215);
    }

    [Fact]
    public void VisibleWithStart_RendersElapsedMMSS()
    {
        var start = DateTime.UtcNow.AddSeconds(-75);
        var cut = RenderComponent<CallTimer>(p => p
            .Add(c => c.Visible, true)
            .Add(c => c.StartUtc, start));

        var text = cut.Find(".call-timer").TextContent;
        Assert.Matches(@"\d{2}:\d{2}", text);
        Assert.InRange(ParseSeconds(text), 75, 85); // 75 s (+ scheduling tolerance)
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
        Assert.InRange(ParseSeconds(cut.Find(".call-timer").TextContent), 120, 130);

        cut.SetParametersAndRender(p => p.Add(c => c.StartUtc, DateTime.UtcNow));
        Assert.InRange(ParseSeconds(cut.Find(".call-timer").TextContent), 0, 3);
    }
}
