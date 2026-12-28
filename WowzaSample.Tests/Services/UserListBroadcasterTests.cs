using Microsoft.AspNetCore.SignalR;
using Moq;
using WowzaSample.Hubs;
using WowzaSample.Models;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>
/// Behavior tests for the coalesced, delta-based user-list broadcaster
/// (perf P2 + D1). Timing margins: coalesce window is 100 ms; waits use 350 ms.
/// </summary>
public class UserListBroadcasterTests
{
    private static (UserListBroadcaster Broadcaster, CallRegistry Registry, List<string> Sent) Create()
    {
        var registry = new CallRegistry();
        var sent = new List<string>();
        var allProxy = new Mock<IWebRTCHub>();

        allProxy
            .Setup(p => p.userJoined(It.IsAny<User>()))
            .Callback<User>(u => sent.Add($"joined:{u.ConnectionId}"))
            .Returns(Task.CompletedTask);
        allProxy
            .Setup(p => p.userLeft(It.IsAny<string>()))
            .Callback<string>(id => sent.Add($"left:{id}"))
            .Returns(Task.CompletedTask);
        allProxy
            .Setup(p => p.userBusy(It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<string, bool>((id, busy) => sent.Add($"busy:{id}:{busy}"))
            .Returns(Task.CompletedTask);
        allProxy // #4: periodic FULL resync frames (per room group)
            .Setup(p => p.updateUserList(It.IsAny<List<User>>()))
            .Callback<List<User>>(l => sent.Add($"full:{l.Count}"))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubClients<IWebRTCHub>>();
        clientsMock.Setup(c => c.All).Returns(allProxy.Object);
        // N9: deltas now fan out per room group.
        clientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(allProxy.Object);

        var hubContextMock = new Mock<IHubContext<WebRTCHub, IWebRTCHub>>();
        hubContextMock.Setup(c => c.Clients).Returns(clientsMock.Object);

        return (new UserListBroadcaster(hubContextMock.Object, registry), registry, sent);
    }

    // Fixed wait: the coalesce window is 100 ms, so 350 ms is a generous margin.
    private static Task WaitForBroadcastAsync() => Task.Delay(350);

    [Fact]
    public async Task NotifyChanged_Burst_CoalescesIntoSingleDeltaPass()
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

            // One burst → one snapshot read → exactly 5 join deltas (and, above
            // all, NOT one full updateUserList frame per notification).
            Assert.Equal(5, sent.Count);
            Assert.All(sent, s => Assert.StartsWith("joined:", s));
        }
    }

    [Fact]
    public async Task NotifyChanged_SendsBusyDeltaOnStateFlip()
    {
        var (broadcaster, registry, sent) = Create();
        using (broadcaster)
        {
            var alice = new User { Username = "Alice", ConnectionId = "conn-a" };
            var bob = new User { Username = "Bob", ConnectionId = "conn-b" };
            registry.AddUser(alice);
            registry.AddUser(bob);

            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();
            sent.Clear(); // baseline joins discarded

            registry.TryStartCall(alice, bob);
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();

            Assert.Equal(2, sent.Count);
            Assert.Contains("busy:conn-a:True", sent);
            Assert.Contains("busy:conn-b:True", sent);
        }
    }

    [Fact]
    public async Task NotifyChanged_LeftDeltaOnRemove()
    {
        var (broadcaster, registry, sent) = Create();
        using (broadcaster)
        {
            registry.AddUser(new User { Username = "Alice", ConnectionId = "conn-a" });
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();
            sent.Clear();

            registry.RemoveUser("conn-a");
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();

            Assert.Single(sent);
            Assert.Contains("left:conn-a", sent);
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
            Assert.Contains("joined:conn-a", sent);
            sent.Clear();

            registry.AddUser(new User { Username = "Bob", ConnectionId = "conn-b" });
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync();

            Assert.Single(sent);
            Assert.Contains("joined:conn-b", sent);
        }
    }

    [Fact]
    public async Task PeriodicFullResync_ReplacesDeltasOnceWindowElapses()
    {
        var (broadcaster, registry, sent) = Create();
        broadcaster.FullSyncEvery = TimeSpan.FromMilliseconds(150);
        using (broadcaster)
        {
            registry.AddUser(new User { Username = "Alice", ConnectionId = "conn-a" });
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync(); // ~100 ms after ctor: still a delta
            Assert.DoesNotContain(sent, s => s.StartsWith("full:"));
            sent.Clear();

            await Task.Delay(150);
            registry.AddUser(new User { Username = "Bob", ConnectionId = "conn-b" });
            broadcaster.NotifyChanged();
            await WaitForBroadcastAsync(); // window elapsed: #4 FULL frame instead

            Assert.Contains("full:2", sent);
            Assert.DoesNotContain("joined:conn-b", sent);
        }
    }
}
