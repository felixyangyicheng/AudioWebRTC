using Microsoft.AspNetCore.SignalR;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WowzaSample.Hubs;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Hubs;

/// <summary>N2/N8: token-bucket throttle + scope behavior of the hub filter.</summary>
public class ThrottlingHubFilterTests
{
    private static ThrottlingHubFilter CreateFilter(double perSecond, double burst)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Limits:HubMessagesPerSecond"] = perSecond.ToString(),
                ["Limits:HubMessageBurst"] = burst.ToString(),
            })
            .Build();

        return new ThrottlingHubFilter(
            NullLogger<ThrottlingHubFilter>.Instance, config);
    }

    private static HubCallerContext Caller(string connectionId)
    {
        var caller = new Mock<HubCallerContext>();
        caller.Setup(c => c.ConnectionId).Returns(connectionId);
        return caller.Object;
    }

    private static Hub HubInstance() => new Mock<WebRTCHub>(
        new Mock<ICallRegistry>().Object,
        new Mock<IUserListBroadcaster>().Object,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<WebRTCHub>.Instance,
        NullCdrWriter.Instance).Object;

    private static HubInvocationContext Ctx(string connectionId = "c-1")
        => new(
            Caller(connectionId),
            new ServiceCollection().BuildServiceProvider(),
            HubInstance(),
            typeof(WebRTCHub).GetMethod(nameof(WebRTCHub.Touch))!,
            []);

    /// <summary>A SendSignal invocation carrying the given wire frame.</summary>
    private static HubInvocationContext SignalCtx(string signal, string connectionId = "c-1")
        => new(
            Caller(connectionId),
            new ServiceCollection().BuildServiceProvider(),
            HubInstance(),
            typeof(WebRTCHub).GetMethod(nameof(WebRTCHub.SendSignal))!,
            [signal, "conn-target"]);

    private static HubLifetimeContext Lifetime(string connectionId)
        => new(Caller(connectionId), new ServiceCollection().BuildServiceProvider(), HubInstance());

    private static HubLifetimeContext ConnLifetime(string connectionId, IPAddress? ip)
    {
        var caller = new Mock<HubCallerContext>();
        caller.Setup(c => c.ConnectionId).Returns(connectionId);
        if (ip is not null)
        {
            var features = new FeatureCollection();
            features.Set<Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature>(
                new TestHttpContextFeature { HttpContext = new DefaultHttpContext { Connection = { RemoteIpAddress = ip } } });
            caller.SetupGet(c => c.Features).Returns(features);
        }
        return new(caller.Object, new ServiceCollection().BuildServiceProvider(), HubInstance());
    }

    /// <summary>11.0 moved IHttpContextFeature into Http.Connections without a
    /// public concrete — provide our own for the fake hub context.</summary>
    private sealed class TestHttpContextFeature : Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature
    {
        public Microsoft.AspNetCore.Http.HttpContext? HttpContext { get; set; } = new DefaultHttpContext();
    }

    [Fact]
    public async Task NewConnectionsAreCappedPerIpPerMinute()
    {
        var f = CreateFilter(perSecond: 1000, burst: 1000); // message budget irrelevant here

        for (var i = 0; i < 30; i++) // default Limits:NewConnectionsPerMinutePerIp = 30
        {
            await f.OnConnectedAsync(ConnLifetime($"c{i}", IPAddress.Loopback), static _ => Task.CompletedTask);
        }

        await Assert.ThrowsAsync<HubException>(
            () => f.OnConnectedAsync(ConnLifetime("c31", IPAddress.Loopback), static _ => Task.CompletedTask));

        // another IP is unaffected; non-HTTP hosts (no HttpContext) skip the limiter
        await f.OnConnectedAsync(ConnLifetime("d0", IPAddress.IPv6Loopback), static _ => Task.CompletedTask);
        await f.OnConnectedAsync(ConnLifetime("e0", null), static _ => Task.CompletedTask);
    }

    private static async Task<bool> InvokeAsync(ThrottlingHubFilter f, HubInvocationContext ctx)
    {
        var invoked = false;
        await f.InvokeMethodAsync(ctx, _ =>
        {
            invoked = true;
            return ValueTask.FromResult<object?>(null);
        });
        return invoked;
    }

    [Fact]
    public async Task BurstIsAllowedThenMessagesAreDropped()
    {
        var f = CreateFilter(perSecond: 1, burst: 5);
        var ctx = Ctx();

        // Prime the bucket via connect.
        await f.OnConnectedAsync(Lifetime("c-1"), _ => Task.CompletedTask);

        var allowed = 0;
        for (var i = 0; i < 8; i++)
        {
            if (await InvokeAsync(f, ctx))
            {
                allowed++;
            }
        }

        Assert.InRange(allowed, 5, 6); // burst of 5 (+~0 refill within ms)
    }

    [Fact]
    public async Task RefillRestoresThroughput()
    {
        var f = CreateFilter(perSecond: 20, burst: 1);
        var ctx = Ctx();

        await f.OnConnectedAsync(Lifetime("c-1"), _ => Task.CompletedTask);

        Assert.True(await InvokeAsync(f, ctx));  // uses the single token
        Assert.False(await InvokeAsync(f, ctx)); // empty

        await Task.Delay(150); // +3 tokens at 20/s

        Assert.True(await InvokeAsync(f, ctx));
    }

    [Fact]
    public async Task BucketsAreIsolatedPerConnectionAndReleasedOnDisconnect()
    {
        var f = CreateFilter(perSecond: 1, burst: 2);
        var a = Ctx("conn-a");
        var b = Ctx("conn-b");

        Assert.True(await InvokeAsync(f, a));
        Assert.True(await InvokeAsync(f, a));
        Assert.False(await InvokeAsync(f, a));   // a exhausted

        Assert.True(await InvokeAsync(f, b));    // b unaffected

        await f.OnDisconnectedAsync(
            Lifetime("conn-a"), null,
            static (_, _) => Task.CompletedTask);

        Assert.True(await InvokeAsync(f, a));    // fresh bucket after reconnect
    }

    [Fact]
    public async Task OverBudget_SdpSignalsAreRescuedWhileCandidatesDrop()
    {
        var f = CreateFilter(perSecond: 1, burst: 2);
        await f.OnConnectedAsync(Lifetime("c-1"), _ => Task.CompletedTask);

        // Exhaust the bucket with plain candidates.
        var candidate = """{"candidate":{"candidate":"candidate:1 1 udp 1 127.0.0.1 9 typ host"}}""";
        Assert.True(await InvokeAsync(f, SignalCtx(candidate)));
        Assert.True(await InvokeAsync(f, SignalCtx(candidate)));
        Assert.False(await InvokeAsync(f, SignalCtx(candidate))); // over budget: dropped

        // An SDP offer/answer over the same exhausted bucket still gets relayed.
        Assert.True(await InvokeAsync(f, SignalCtx("""{"type":"offer","sdp":"v=0"}""")));
        Assert.True(await InvokeAsync(f, SignalCtx("""{"type":"answer","sdp":"v=0"}""")));

        // Non-JSON garbage is not rescued; Touch stays droppable.
        Assert.False(await InvokeAsync(f, SignalCtx("not-json")));
        Assert.False(await InvokeAsync(f, Ctx()));
    }
}
