using WowzaSample.Models;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>Direct behavior tests for the indexed CallRegistry (perf P5).</summary>
public class CallRegistryTests
{
    private static User U(string name, string id) => new() { Username = name, ConnectionId = id };

    [Fact]
    public void TryStartCall_RejectsWhenEitherUserBusy()
    {
        var r = new CallRegistry();
        var alice = U("Alice", "a");
        var bob = U("Bob", "b");
        var carol = U("Carol", "c");

        Assert.True(r.TryStartCall(alice, bob));
        Assert.False(r.TryStartCall(alice, carol)); // alice busy
        Assert.False(r.TryStartCall(carol, bob));   // bob busy
        Assert.True(r.TryStartCall(carol, U("Dave", "d")));
    }

    [Fact]
    public void AreInSameCall_TrueOnlyWithinOneCall()
    {
        var r = new CallRegistry();
        // Two disjoint calls: Alice–Charlie and Bob–Dave.
        Assert.True(r.TryStartCall(U("Alice", "a"), U("Charlie", "c")));
        Assert.True(r.TryStartCall(U("Bob", "b"), U("Dave", "d")));

        Assert.True(r.AreInSameCall("a", "c"));
        Assert.False(r.AreInSameCall("a", "b")); // both in calls, but different ones
        Assert.False(r.AreInSameCall("a", "missing"));
    }

    [Fact]
    public void LeaveCall_PairTeardownClearsAllIndexEntries()
    {
        var r = new CallRegistry();
        var alice = U("Alice", "a");
        var bob = U("Bob", "b");
        r.TryStartCall(alice, bob);

        var outcome = r.LeaveCall("a");

        Assert.Single(outcome.Peers);
        Assert.Equal("b", outcome.Peers[0].ConnectionId);
        Assert.True(outcome.CallDestroyed);
        Assert.NotNull(outcome.StartedUtc);
        Assert.False(r.IsInCall("a"));
        Assert.False(r.IsInCall("b")); // call dropped below two members
        Assert.True(r.TryStartCall(alice, bob)); // both free again
    }

    [Fact]
    public void GetUserListSnapshot_ComputesInCallFlags()
    {
        var r = new CallRegistry();
        r.AddUser(U("Alice", "a"));
        r.AddUser(U("Bob", "b"));
        r.AddUser(U("Carol", "c"));
        r.TryStartCall(r.FindUser("a")!, r.FindUser("c")!);

        var snapshot = r.GetUserListSnapshot();

        Assert.Equal(3, snapshot.Count);
        Assert.True(snapshot.Single(u => u.ConnectionId == "a").InCall);
        Assert.False(snapshot.Single(u => u.ConnectionId == "b").InCall);
        Assert.True(snapshot.Single(u => u.ConnectionId == "c").InCall);
    }

    [Fact]
    public void OfferRemoval_ScopedToCallerAndCallee()
    {
        var r = new CallRegistry();
        var alice = U("Alice", "a");
        var bob = U("Bob", "b");
        var carol = U("Carol", "c");
        r.AddOffer(alice, bob);
        r.AddOffer(alice, carol);
        r.AddOffer(bob, carol);

        Assert.Equal(1, r.RemoveOffer("a", "b"));          // alice->bob only
        Assert.Equal(1, r.RemoveOffersByCaller("a"));      // remaining alice offer
        Assert.Single(r.SnapshotOffers());                  // bob->carol untouched
    }
}
