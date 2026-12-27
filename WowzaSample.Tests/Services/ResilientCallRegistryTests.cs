using Moq;
using WowzaSample.Hubs;
using WowzaSample.Models;
using WowzaSample.Services;

using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>T: resilience decorator behavior (retry / terminal domain error / passthrough).</summary>
public class ResilientCallRegistryTests
{
    private static ResilientCallRegistry Wrap(Mock<ICallRegistry> inner)
        => new(inner.Object, NullLogger<ResilientCallRegistry>.Instance);

    [Fact]
    public async Task Dispose_ForwardsToSyncInner()
    {
        var inner = new Mock<ICallRegistry>();
        inner.As<IDisposable>();

        await Wrap(inner).DisposeAsync();

        inner.As<IDisposable>().Verify(i => i.Dispose(), Times.Once);
    }

    [Fact]
    public async Task Dispose_PrefersAsyncInnerOverSync()
    {
        var inner = new Mock<ICallRegistry>();
        inner.As<IAsyncDisposable>();
        inner.As<IDisposable>();

        await Wrap(inner).DisposeAsync();

        inner.As<IAsyncDisposable>().Verify(i => i.DisposeAsync(), Times.Once);
        inner.As<IDisposable>().Verify(i => i.Dispose(), Times.Never);
    }

    [Fact]
    public async Task TransientFaults_AreRetriedThenSucceed()
    {
        var inner = new Mock<ICallRegistry>();
        var attempts = 0;
        inner.Setup(r => r.FindUserAsync("a")).Returns(() =>
        {
            attempts++;
            if (attempts < 3)
            {
                throw new TimeoutException("redis blip");
            }

            return new ValueTask<User?>(new User { ConnectionId = "a", Username = "Alice" });
        });

        var r = Wrap(inner);
        var user = await r.FindUserAsync("a");

        Assert.NotNull(user);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task PersistentFaults_SurfaceAsCallStateUnavailable()
    {
        var inner = new Mock<ICallRegistry>();
        inner.Setup(r => r.IsInCallAsync(It.IsAny<string>()))
            .Throws(() => new TimeoutException("down"));

        var r = Wrap(inner);

        await Assert.ThrowsAsync<CallStateUnavailableException>(() => r.IsInCallAsync("a").AsTask());
    }

    [Fact]
    public async Task NonTransientFaults_PassThroughImmediately()
    {
        var inner = new Mock<ICallRegistry>();
        inner.Setup(r => r.TryAddUserAsync(It.IsAny<User>()))
            .Throws(() => new InvalidOperationException("bug, not infra"));

        var r = Wrap(inner);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => r.TryAddUserAsync(new User { ConnectionId = "a" }).AsTask());
        Assert.Equal("bug, not infra", ex.Message);
    }

    [Fact]
    public async Task HubDegrades_PolitelyWhenBackendUnavailable()
    {
        var inner = new Mock<ICallRegistry>();
        inner.Setup(r => r.TryAddUserAsync(It.IsAny<User>()))
            .Throws(() => new TimeoutException("down"));
        var registry = new ResilientCallRegistry(inner.Object, NullLogger<ResilientCallRegistry>.Instance);

        var clients = new Mock<IHubCallerClients<IWebRTCHub>>();
        var caller = new Mock<IWebRTCHub>();
        clients.Setup(c => c.Caller).Returns(caller.Object);

        var context = new Mock<HubCallerContext>();
        context.Setup(c => c.ConnectionId).Returns("conn-x");

        var hub = new WebRTCHub(registry, Mock.Of<IUserListBroadcaster>(),
            NullLogger<WebRTCHub>.Instance, NullCdrWriter.Instance)
        {
            Clients = clients.Object,
            Context = context.Object,
        };

        var returnedId = await hub.Join("alice", "Main");

        Assert.Equal(string.Empty, returnedId); // 1.9: empty = the join was rejected
        caller.Verify(
            p => p.callDeclined(
                It.Is<User>(u => u.Username == "alice" && u.ConnectionId == "conn-x"),
                It.Is<string>(m => m.Contains("temporarily unavailable"))),
            Times.Once);
    }
}
