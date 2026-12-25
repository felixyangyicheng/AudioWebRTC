using WowzaSample.Models;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>
/// Contract-level behavior suite shared by every <see cref="ICallRegistry"/>
/// implementation (perf/scale P15): the in-process CallRegistry and, when
/// WEBRTC_REDIS_CONNECTION is set, the distributed RedisCallRegistry.
/// </summary>
public abstract class CallRegistryBehaviorTests
{
    /// <summary>Returns null to skip the suite (e.g. no Redis available).</summary>
    protected abstract Task<ICallRegistry?> CreateAsync();

    protected virtual Task CleanupAsync(ICallRegistry registry) => Task.CompletedTask;

    private static User U(string name, string id) => new() { Username = name, ConnectionId = id };

    private async Task RunAsync(Func<ICallRegistry, Task> body)
    {
        var registry = await CreateAsync();
        if (registry is null)
        {
            return; // suite skipped (no backend configured)
        }
        try
        {
            await body(registry);
        }
        finally
        {
            await CleanupAsync(registry);
        }
    }

    [Fact]
    public Task AddFindRemoveUser() => RunAsync(async r =>
    {
        await r.AddUserAsync(U("Alice", "a"));
        var found = await r.FindUserAsync("a");
        Assert.NotNull(found);
        Assert.Equal("Alice", found.Username);

        await r.RemoveUserAsync("a");
        Assert.Null(await r.FindUserAsync("a"));
    });

    [Fact]
    public Task TryStartCall_AtomicBusyCheck() => RunAsync(async r =>
    {
        var alice = U("Alice", "a");
        var bob = U("Bob", "b");
        var carol = U("Carol", "c");

        Assert.True(await r.TryStartCallAsync(alice, bob));
        Assert.True(await r.IsInCallAsync("a"));
        Assert.True(await r.AreInSameCallAsync("a", "b"));
        Assert.False(await r.AreInSameCallAsync("a", "c"));

        Assert.False(await r.TryStartCallAsync(alice, carol)); // alice busy
    });

    [Fact]
    public Task AreInSameCall_DisjointCalls() => RunAsync(async r =>
    {
        Assert.True(await r.TryStartCallAsync(U("Alice", "a"), U("Charlie", "c")));
        Assert.True(await r.TryStartCallAsync(U("Bob", "b"), U("Dave", "d")));

        Assert.True(await r.AreInSameCallAsync("a", "c"));
        Assert.True(await r.AreInSameCallAsync("b", "d"));
        Assert.False(await r.AreInSameCallAsync("a", "b")); // both busy, different calls
    });

    [Fact]
    public Task LeaveCall_PairTeardownFreesBothParties() => RunAsync(async r =>
    {
        var alice = U("Alice", "a");
        var bob = U("Bob", "b");
        Assert.True(await r.TryStartCallAsync(alice, bob));

        var peers = await r.LeaveCallAsync("a");

        Assert.Single(peers);
        Assert.Equal("b", peers[0].ConnectionId);
        Assert.False(await r.IsInCallAsync("a"));
        Assert.False(await r.IsInCallAsync("b"));
        Assert.True(await r.TryStartCallAsync(alice, bob)); // free again
    });

    [Fact]
    public Task Snapshot_SetsInCallFlags() => RunAsync(async r =>
    {
        await r.AddUserAsync(U("Alice", "a"));
        await r.AddUserAsync(U("Bob", "b"));
        await r.AddUserAsync(U("Carol", "c"));
        var alice = (await r.FindUserAsync("a"))!;
        var carol = (await r.FindUserAsync("c"))!;
        Assert.True(await r.TryStartCallAsync(alice, carol));

        var snapshot = await r.GetUserListSnapshotAsync();

        Assert.Equal(3, snapshot.Count);
        Assert.True(snapshot.Single(u => u.ConnectionId == "a").InCall);
        Assert.False(snapshot.Single(u => u.ConnectionId == "b").InCall);
        Assert.True(snapshot.Single(u => u.ConnectionId == "c").InCall);
    });

    [Fact]
    public Task Offers_AddRemoveScoped() => RunAsync(async r =>
    {
        var alice = U("Alice", "a");
        var bob = U("Bob", "b");
        var carol = U("Carol", "c");

        await r.AddOfferAsync(alice, bob);
        await r.AddOfferAsync(alice, carol);
        await r.AddOfferAsync(bob, carol);

        Assert.Equal(1, await r.RemoveOfferAsync("a", "b"));   // targeted pair
        Assert.Equal(0, await r.RemoveOfferAsync("a", "b"));   // already gone
        Assert.Equal(1, await r.RemoveOffersByCallerAsync("a")); // the alice->carol one

        var remaining = await r.SnapshotOffersAsync();
        Assert.Single(remaining);
        Assert.Equal("b", remaining[0].Caller.ConnectionId);
        Assert.Equal("c", remaining[0].Callee.ConnectionId);
    });

    [Fact]
    public Task DuplicateOfferFromSameCallerIsIgnored() => RunAsync(async r =>
    {
        var alice = U("Alice", "a");
        var bob = U("Bob", "b");

        await r.AddOfferAsync(alice, bob);
        await r.AddOfferAsync(alice, bob); // same pair twice

        Assert.Single(await r.SnapshotOffersAsync());
    });
}

public sealed class InMemoryCallRegistryBehaviorTests : CallRegistryBehaviorTests
{
    protected override Task<ICallRegistry?> CreateAsync() => Task.FromResult<ICallRegistry?>(new CallRegistry());
}

/// <summary>
/// Runs the same suite against a real Redis when WEBRTC_REDIS_CONNECTION is
/// provided (e.g. "localhost:6379,defaultDatabase=15"); otherwise no-ops.
/// A unique key prefix per test run keeps parallel CI runs isolated.
/// </summary>
public sealed class RedisCallRegistryBehaviorTests : CallRegistryBehaviorTests
{
    private static readonly string? Connection = Environment.GetEnvironmentVariable("WEBRTC_REDIS_CONNECTION");
    private readonly string _prefix = $"webrtctest:{Guid.NewGuid():N}:";

    protected override Task<ICallRegistry?> CreateAsync()
    {
        if (Connection is null)
        {
            return Task.FromResult<ICallRegistry?>(null);
        }

        return Task.FromResult<ICallRegistry?>(new RedisCallRegistry(Connection, _prefix));
    }

    protected override async Task CleanupAsync(ICallRegistry registry)
    {
        if (registry is IDisposable d)
        {
            d.Dispose();
        }

        await Task.CompletedTask;
    }
}
