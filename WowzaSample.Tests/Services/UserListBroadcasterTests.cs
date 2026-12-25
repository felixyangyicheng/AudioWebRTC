using Microsoft.AspNetCore.SignalR;
using Moq;
using WowzaSample.Hubs;
using WowzaSample.Models;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>
/// Behavior tests for the coalesced user-list broadcaster (perf P2).
/// Timing margins: coalesce window is 100 ms; waits use 300–400 ms.
/// </summary>
public class UserListBroadcasterTests
{
    private static (UserListBroadcaster Broadcaster, CallRegistry Registry, List<List<User>> Sent) Create()
    {
        var registry = new CallRegistry();
        var allProxy = new Mock<IWebRTCHub>();

        var sent = new List<List<User>>();
        allProxy
            .Setup(p => p.updateUserList(It.IsAny<List<User>>()))
            .Callback<List<User>>(l => sent.Add(l))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubClients<IWebRTCHub>>();
        clientsMock.Setup(c => c.All).Returns(allProxy.Object);

        var hubContextMock = new Mock<IHubContext<WebRTCHub, IWebRTCHub>>();
        hubContextMock.Setup(c => c.Clients).Returns(clientsMock.Object);

        return (new UserListBroadcaster(hubContextMock.Object, registry), registry, sent);
    }

    // Fixed wait: the coalesce window is 100 ms, so 350 ms is a generous margin.
    private static Task WaitForBroadcastAsync() => Task.Delay(350);

    [Fact]
    public async Task NotifyChanged_Burst_CoalescesIntoSingleSend()
    {
        var (broadcaster, registry, sent) = Create();
        using (broadcaster)
        {
            for (var i = 0; i < 5; i++)
            {
                registry.AddUser(new User { Username = $"u{i}", ConnectionId = $"conn-{i}" });
                broadcaster.NotifyChanged();
            }

            await WaitForBroadcastAsync();

            Assert.Single(sent);
            // The single frame carries the latest state (all 5 users).
            Assert.Equal(5, sent[0].Count);
        }
    }

    [Fact]
    public async Task NotifyChanged_SnapshotCarriesInCallFlags()
    {
        var (broadcaster, registry, sent) = Create();
        using (broadcaster)
        {
            var alice = new User { Username = "Alice", ConnectionId = "conn-a" };
            var bob = new User { Username = "Bob", ConnectionId = "conn-b" };
            registry.AddUser(alice);
            registry.AddUser(bob);
            registry.TryStartCall(alice, bob);

            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();

            Assert.Single(sent);
            Assert.All(sent[0], u => Assert.True(u.InCall));
        }
    }

    [Fact]
    public async Task NotifyChanged_AfterSendFired_SchedulesSecondSend()
    {
        var (broadcaster, registry, sent) = Create();
        using (broadcaster)
        {
            registry.AddUser(new User { Username = "Alice", ConnectionId = "conn-a" });
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();

            registry.AddUser(new User { Username = "Bob", ConnectionId = "conn-b" });
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();

            Assert.Equal(2, sent.Count);
            Assert.Equal(2, sent[^1].Count);
        }
    }
}
