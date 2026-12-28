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

    /// <summary>Limited-capacity variant for S3 tests; null = suite not supported/skipped.</summary>
    protected abstract Task<ICallRegistry?> CreateWithLimitsAsync(int maxUsers, int maxOffersPerCaller);

    /// <summary>B8 variant carrying a distinct-room budget; null = skip.</summary>
    protected virtual Task<ICallRegistry?> CreateWithRoomCapAsync(int maxRooms)
        => Task.FromResult<ICallRegistry?>(null);

    /// <summary>E25 variant carrying a per-conference participant cap; null = skip.</summary>
    protected virtual Task<ICallRegistry?> CreateWithCallCapAsync(int maxParticipants)
        => Task.FromResult<ICallRegistry?>(null);

    protected virtual Task CleanupAsync(ICallRegistry registry) => Task.CompletedTask;

    private static User U(string name, string id) => new() { Username = name, ConnectionId = id };

    private async Task RunAsync(Func<ICallRegistry, Task> body)
        => await RunCoreAsync(await CreateAsync(), body);

    private async Task RunCoreAsync(ICallRegistry? registry, Func<ICallRegistry, Task> body)
    {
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
        Assert.True(await r.TryAddUserAsync(U("Alice", "a")));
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

        var outcome = await r.LeaveCallAsync("a");

        Assert.Single(outcome.Peers);
        Assert.Equal("b", outcome.Peers[0].ConnectionId);
        Assert.True(outcome.CallDestroyed);
        Assert.NotNull(outcome.StartedUtc); // CDR start stamp survives
        Assert.False(await r.IsInCallAsync("a"));
        Assert.False(await r.IsInCallAsync("b"));
        Assert.True(await r.TryStartCallAsync(alice, bob)); // free again
    });

    [Fact]
    public Task Snapshot_SetsInCallFlags() => RunAsync(async r =>
    {
        Assert.True(await r.TryAddUserAsync(U("Alice", "a")));
        Assert.True(await r.TryAddUserAsync(U("Bob", "b")));
        Assert.True(await r.TryAddUserAsync(U("Carol", "c")));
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

        Assert.True(await r.TryAddOfferAsync(alice, bob));
        Assert.True(await r.TryAddOfferAsync(alice, carol));
        Assert.True(await r.TryAddOfferAsync(bob, carol));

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

        Assert.True(await r.TryAddOfferAsync(alice, bob));
        Assert.True(await r.TryAddOfferAsync(alice, bob)); // same pair twice (still "added")

        Assert.Single(await r.SnapshotOffersAsync());
    });

    [Fact]
    public Task Touch_KeepsStateUsable() => RunAsync(async r =>
    {
        Assert.True(await r.TryAddUserAsync(U("Alice", "a")));
        await r.TouchAsync("a"); // no-op in-process, TTL refresh on Redis
        Assert.NotNull(await r.FindUserAsync("a"));
    });

    // ── M1 mesh: JoinCall ──

    [Fact]
    public Task JoinCall_AddsThirdMemberAndReturnsOthers() => RunAsync(async r =>
    {
        Assert.True(await r.TryStartCallAsync(U("Alice", "a"), U("Bob", "b")));

        var others = await r.JoinCallAsync(U("Carol", "c"), "a");

        Assert.NotNull(others);
        Assert.Equal(2, others!.Count); // Alice + Bob, never the joiner
        Assert.DoesNotContain(others, u => u.ConnectionId == "c");
        Assert.True(await r.IsInCallAsync("c"));
        Assert.True(await r.AreInSameCallAsync("c", "b"));
    });

    [Fact]
    public Task JoinCall_RejectsBusyJoinerAndMissingCall() => RunAsync(async r =>
    {
        Assert.True(await r.TryStartCallAsync(U("Alice", "a"), U("Bob", "b")));
        Assert.True(await r.TryStartCallAsync(U("Carol", "c"), U("Dave", "d")));

        Assert.Null(await r.JoinCallAsync(U("Carol", "c"), "a")); // c already in another call
        Assert.Null(await r.JoinCallAsync(U("Eve", "e"), "zzz"));  // no such call
    });

    [Fact]
    public Task JoinCall_IsIdempotent() => RunAsync(async r =>
    {
        Assert.True(await r.TryStartCallAsync(U("Alice", "a"), U("Bob", "b")));

        var first = await r.JoinCallAsync(U("Carol", "c"), "a");
        var again = await r.JoinCallAsync(U("Carol", "c"), "a");

        Assert.NotNull(first);
        Assert.Equal(2, first!.Count);
        Assert.NotNull(again);
        Assert.Equal(2, again!.Count); // no duplicate membership
        Assert.Single(
            (await r.SnapshotCallsAsync()).SelectMany(c => c.Users),
            u => u.ConnectionId == "c");
    });

    [Fact]
    public Task MeshCall_LeaveKeepsCallAliveForRemainingMembers() => RunAsync(async r =>
    {
        Assert.True(await r.TryStartCallAsync(U("Alice", "a"), U("Bob", "b")));
        Assert.NotNull(await r.JoinCallAsync(U("Carol", "c"), "a"));

        var outcome2 = await r.LeaveCallAsync("a");

        Assert.Equal(2, outcome2.Peers.Count); // bob + carol remain in a live call
        Assert.False(outcome2.CallDestroyed);
        Assert.True(await r.IsInCallAsync("b"));
        Assert.True(await r.AreInSameCallAsync("b", "c"));

        var remaining = await r.LeaveCallAsync("b");
        Assert.Single(remaining.Peers); // only carol left → call torn down
        Assert.True(remaining.CallDestroyed);
        Assert.False(await r.IsInCallAsync("c"));
    });

    // ── S3 capacity guards ──

    [Fact]
    public async Task UserCapacityLimit_RejectsExtraUsers()
    {
        var r = await CreateWithLimitsAsync(2, 0);
        if (r is null) return;
        try
        {
            Assert.True(await r.TryAddUserAsync(U("Alice", "a")));
            Assert.True(await r.TryAddUserAsync(U("Bob", "b")));
            Assert.False(await r.TryAddUserAsync(U("Carol", "c"))); // over cap
            Assert.True(await r.TryAddUserAsync(U("Alice2", "a")));  // same connection refreshes
        }
        finally { await CleanupAsync(r); }
    }

    [Fact]
    public async Task OfferCapacityLimit_RejectsFourthPendingCall()
    {
        var r = await CreateWithLimitsAsync(0, 2);
        if (r is null) return;
        try
        {
            var alice = U("Alice", "a");
            Assert.True(await r.TryAddOfferAsync(alice, U("Bob", "b")));
            Assert.True(await r.TryAddOfferAsync(alice, U("Carol", "c")));
            Assert.False(await r.TryAddOfferAsync(alice, U("Dave", "d"))); // over cap
            Assert.True(await r.TryAddOfferAsync(U("Zoe", "z"), U("Dave", "d"))); // other caller unaffected
        }
        finally { await CleanupAsync(r); }
    }

    [Fact]
    public async Task RoomBudget_RejectsThirdRoomUntilOneIsFreed()
    {
        var r = await CreateWithRoomCapAsync(2);
        if (r is null) return;
        try
        {
            static User UR(string name, string id, string room) =>
                new() { Username = name, ConnectionId = id, Room = room };

            Assert.True(await r.TryAddUserAsync(UR("A", "a", "One")));
            Assert.True(await r.TryAddUserAsync(UR("B", "b", "Two")));
            Assert.False(await r.TryAddUserAsync(UR("C", "c", "Three"))); // B8: new room over budget
            Assert.True(await r.TryAddUserAsync(UR("D", "d", "One")));    // existing room always admits

            await r.RemoveUserAsync("b"); // frees "Two" (reclaim/self-prune per implementation)
            Assert.True(await r.TryAddUserAsync(UR("E", "e", "Three")));
        }
        finally { await CleanupAsync(r); }
    }

    [Fact]
    public async Task RelayCheck_OnlyWithinALiveSharedCall()
    {
        var r = await CreateAsync();
        if (r is null) return;
        try
        {
            Assert.True(await r.TryAddUserAsync(U("Alice", "a")));
            Assert.True(await r.TryAddUserAsync(U("Bob", "b")));
            Assert.True(await r.TryAddUserAsync(U("Zoe", "z")));

            // No call yet — relay must not flow.
            Assert.Null(await r.RelayCheckAsync("a", "b"));

            Assert.True(await r.TryStartCallAsync(U("Alice", "a"), U("Bob", "b")));
            var sender = await r.RelayCheckAsync("a", "b");
            Assert.NotNull(sender);
            Assert.Equal("Alice", sender!.Username);

            Assert.Null(await r.RelayCheckAsync("a", "z"));    // no shared call
            Assert.Null(await r.RelayCheckAsync("gone", "b")); // sender left
            Assert.Null(await r.RelayCheckAsync("a", "gone")); // target gone
        }
        finally { await CleanupAsync(r); }
    }

    [Fact]
    public async Task JoinCall_RejectsWhenConferenceIsFull()
    {
        var r = await CreateWithCallCapAsync(3);
        if (r is null) return;
        try
        {
            static User UR(string name, string id) => new() { Username = name, ConnectionId = id };
            var a = UR("A", "a");
            var b = UR("B", "b");
            var c = UR("C", "c");
            var d = UR("D", "d");
            foreach (var u in new[] { a, b, c, d })
            {
                Assert.True(await r.TryAddUserAsync(u));
            }

            Assert.True(await r.TryStartCallAsync(a, b));
            Assert.NotNull(await r.JoinCallAsync(c, "a")); // now 3 members: at cap
            Assert.Null(await r.JoinCallAsync(d, "a"));    // E25: 4th refused
            Assert.NotNull(await r.JoinCallAsync(c, "a")); // idempotent re-join unaffected
            Assert.True(await r.IsInCallAsync("d") == false);
        }
        finally { await CleanupAsync(r); }
    }
}

public sealed class InMemoryCallRegistryBehaviorTests : CallRegistryBehaviorTests
{
    protected override Task<ICallRegistry?> CreateAsync() => Task.FromResult<ICallRegistry?>(new CallRegistry());

    protected override Task<ICallRegistry?> CreateWithLimitsAsync(int maxUsers, int maxOffersPerCaller)
        => Task.FromResult<ICallRegistry?>(new CallRegistry(maxUsers, maxOffersPerCaller));

    protected override Task<ICallRegistry?> CreateWithRoomCapAsync(int maxRooms)
        => Task.FromResult<ICallRegistry?>(new CallRegistry(maxRooms: maxRooms));

    protected override Task<ICallRegistry?> CreateWithCallCapAsync(int maxParticipants)
        => Task.FromResult<ICallRegistry?>(new CallRegistry(maxCallParticipants: maxParticipants));
}

/// <summary>
/// Runs the same suite against a real Redis when WEBRTC_REDIS_CONNECTION is
/// provided (e.g. "localhost:6379,defaultDatabase=15"); otherwise no-ops.
/// A unique key prefix per test run keeps parallel CI runs isolated.
/// </summary>
public sealed class RedisCallRegistryBehaviorTests : CallRegistryBehaviorTests
{
    private static readonly string? Connection = Environment.GetEnvironmentVariable("WEBRTC_REDIS_CONNECTION");
    // N3: single hash tag → all keys of this run land on one cluster slot.
    private readonly string _prefix = $"{{wtest{Guid.NewGuid():N}}}";

    protected override Task<ICallRegistry?> CreateAsync()
    {
        if (Connection is null)
        {
            return Task.FromResult<ICallRegistry?>(null);
        }

        return Task.FromResult<ICallRegistry?>(new RedisCallRegistry(Connection, _prefix));
    }

    protected override Task<ICallRegistry?> CreateWithLimitsAsync(int maxUsers, int maxOffersPerCaller)
    {
        if (Connection is null)
        {
            return Task.FromResult<ICallRegistry?>(null);
        }

        return Task.FromResult<ICallRegistry?>(
            new RedisCallRegistry(Connection, $"{_prefix}limits{Guid.NewGuid():N}:", maxUsers, maxOffersPerCaller));
    }

    protected override Task<ICallRegistry?> CreateWithRoomCapAsync(int maxRooms)
    {
        if (Connection is null)
        {
            return Task.FromResult<ICallRegistry?>(null);
        }

        return Task.FromResult<ICallRegistry?>(
            new RedisCallRegistry(Connection, $"{_prefix}rooms{Guid.NewGuid():N}:", maxRooms: maxRooms));
    }

    protected override Task<ICallRegistry?> CreateWithCallCapAsync(int maxParticipants)
    {
        if (Connection is null)
        {
            return Task.FromResult<ICallRegistry?>(null);
        }

        return Task.FromResult<ICallRegistry?>(
            new RedisCallRegistry(Connection, $"{_prefix}calls{Guid.NewGuid():N}:",
                maxCallParticipants: maxParticipants));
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
