using Microsoft.AspNetCore.SignalR;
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

    private static HubLifetimeContext Lifetime(string connectionId)
        => new(Caller(connectionId), new ServiceCollection().BuildServiceProvider(), HubInstance());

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
}
