using Microsoft.AspNetCore.SignalR;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using WowzaSample.Hubs;
using WowzaSample.Models;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Hubs;

public class WebRTCHubTests
{
    private const string CallerId = "conn-caller";
    private const string TargetId = "conn-target";

    /// <summary>
    /// Creates a WebRTCHub wired to mocks plus the shared <see cref="CallRegistry"/>.
    /// Returns a builder so each test can customize before calling .Build().
    /// </summary>
    private static HubBuilder CreateHub(string connectionId) => new(connectionId);

    private sealed class HubBuilder(string connectionId)
    {
        public CallRegistry Registry { get; set; } = new();

        public Mock<IHubCallerClients<IWebRTCHub>> ClientsMock { get; } = new();
        public Mock<IWebRTCHub> CallerProxy { get; } = new();
        public Mock<IUserListBroadcaster> BroadcasterMock { get; } = new();
        public Mock<ICdrWriter> CdrMock { get; } = new();
        public Dictionary<string, Mock<IWebRTCHub>> ClientProxies { get; } = new();

        public void AddUser(string username, string connId)
        {
            Registry.AddUser(new User { Username = username, ConnectionId = connId });
        }

        public void AddCall(string callerConnId, string targetConnId)
        {
            var caller = Registry.FindUser(callerConnId)
                         ?? new User { Username = callerConnId, ConnectionId = callerConnId };
            var target = Registry.FindUser(targetConnId)
                         ?? new User { Username = targetConnId, ConnectionId = targetConnId };
            Assert.True(Registry.TryStartCall(caller, target),
                "Setup failed: either user is already in a call.");
        }

        public void AddOffer(string callerConnId, string targetConnId)
        {
            var caller = Registry.FindUser(callerConnId)
                         ?? new User { Username = callerConnId, ConnectionId = callerConnId };
            var target = Registry.FindUser(targetConnId)
                         ?? new User { Username = targetConnId, ConnectionId = targetConnId };
            Registry.AddOffer(caller, target);
        }

        public WebRTCHub Build()
        {
            ClientsMock.Setup(c => c.Caller).Returns(CallerProxy.Object);
            ClientsMock
                .Setup(c => c.Client(It.IsAny<string>()))
                .Returns<string>(id =>
                {
                    if (!ClientProxies.ContainsKey(id))
                        ClientProxies[id] = new Mock<IWebRTCHub>(MockBehavior.Default);
                    return ClientProxies[id].Object;
                });

            var contextMock = new Mock<HubCallerContext>();
            contextMock.Setup(c => c.ConnectionId).Returns(connectionId);

            var groupsMock = new Mock<IGroupManager>();

            var hub = new WebRTCHub(Registry, BroadcasterMock.Object, NullLogger<WebRTCHub>.Instance, CdrMock.Object)
            {
                Clients = ClientsMock.Object,
                Context = contextMock.Object,
                Groups = groupsMock.Object
            };
            return hub;
        }
    }

    // ────────────────────────────── Join ──────────────────────────────

    [Fact]
    public async Task Join_AddsUserAndBroadcastsUpdate()
    {
        var b = CreateHub(CallerId);
        var hub = b.Build();

        await hub.Join("Alice", "Main");

        var user = Assert.Single(b.Registry.SnapshotUsers());
        Assert.Equal("Alice", user.Username);
        Assert.Equal(CallerId, user.ConnectionId);
        Assert.False(user.InCall);

        b.CallerProxy.Verify(
            p => p.updateUserList(It.Is<List<User>>(l => l.Count == 1 && l[0].Username == "Alice")),
            Times.Once); // D1: authoritative full sync goes to the joiner only
        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.Once);
    }

    [Fact]
    public async Task Join_ReturnsConnectionId_OnSuccess()
    {
        var b = CreateHub(CallerId);
        var hub = b.Build();

        Assert.Equal(CallerId, await hub.Join("Alice", "Main"));
    }

    [Fact]
    public async Task Join_WhenLobbyFull_ReturnsEmptyAndDeclines()
    {
        var b = CreateHub(CallerId);
        b.Registry = new CallRegistry(maxUsers: 1);
        b.Registry.AddUser(new User { Username = "Occupant", ConnectionId = "conn-occ" });
        var hub = b.Build();

        var id = await hub.Join("Alice", "Main");

        Assert.Equal(string.Empty, id); // rejection signal for the client
        Assert.DoesNotContain(b.Registry.SnapshotUsers(), u => u.ConnectionId == CallerId);
        b.CallerProxy.Verify(
            p => p.callDeclined(It.Is<User>(x => x.Username == "Alice"),
                It.Is<string>(s => s.Contains("lobby is full"))), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")] // 33 chars
    public async Task Join_InvalidUsername_IsRejectedWithoutRegistering(string username)
    {
        var b = CreateHub(CallerId);
        var hub = b.Build();

        var id = await hub.Join(username, "Main");

        Assert.Equal(string.Empty, id);
        Assert.Empty(b.Registry.SnapshotUsers());
        b.CallerProxy.Verify(
            p => p.callDeclined(It.IsAny<User>(), It.Is<string>(s => s.Contains("1-32"))),
            Times.Once);
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("%dodgy%")]
    [InlineData("tab\there")]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")] // 33 chars
    public async Task Join_InvalidRoomName_IsRejectedNotSilentlyMain(string room)
    {
        var b = CreateHub(CallerId);
        var hub = b.Build();

        var id = await hub.Join("Alice", room);

        Assert.Equal(string.Empty, id); // B8: bad shape is an explicit rejection
        Assert.Empty(b.Registry.SnapshotUsers());
        b.CallerProxy.Verify(
            p => p.callDeclined(It.IsAny<User>(), It.Is<string>(s => s.Contains("Room names"))),
            Times.Once);
    }

    [Fact]
    public async Task Join_EmptyRoom_DefaultsToMain()
    {
        var b = CreateHub(CallerId);
        var hub = b.Build();

        Assert.Equal(CallerId, await hub.Join("Alice", "   "));

        var user = Assert.Single(b.Registry.SnapshotUsers());
        Assert.Equal("Main", user.Room);
    }

    [Fact]
    public async Task Join_DuplicateNameInRoom_GetsDisambiguatingSuffix()
    {
        var b = CreateHub(TargetId);
        b.AddUser("Alice", CallerId);
        var hub = b.Build();

        Assert.Equal(TargetId, await hub.Join("alice", "Main")); // case-insensitive clash

        Assert.Equal("alice (2)", b.Registry.FindUser(TargetId)!.Username);
    }

    [Fact]
    public async Task Join_SameNameInAnotherRoom_StaysUnchanged()
    {
        var b = CreateHub(TargetId);
        b.AddUser("Alice", CallerId); // Main
        var hub = b.Build();

        await hub.Join("Alice", "Lab");

        Assert.Equal("Alice", b.Registry.FindUser(TargetId)!.Username);
    }

    [Fact]
    public async Task GetRecentCalls_ScopedToTheCaller()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.CdrMock.Setup(c => c.RecentAsync(It.IsAny<int>())).Returns(ValueTask.FromResult<List<CallSummary>>(
        [
            new CallSummary(["Alice", "Bob"], DateTime.UtcNow, 12, "hangup"),
            new CallSummary(["Zoe", "Yan"], DateTime.UtcNow, 5, "disconnect"),
        ]));
        var hub = b.Build();

        var list = await hub.GetRecentCalls();

        var row = Assert.Single(list); // B10: strangers' calls are not shown
        Assert.Contains("Alice", row.ParticipantNames);
    }

    [Fact]
    public async Task Join_AppendsToExistingUsers()
    {
        var b = CreateHub(TargetId);
        b.AddUser("Alice", CallerId);
        var hub = b.Build();

        await hub.Join("Bob", "Main");

        var users = b.Registry.SnapshotUsers();
        Assert.Equal(2, users.Count);
        Assert.Contains(users, u => u.Username == "Bob" && u.ConnectionId == TargetId);
    }

    // ────────────────────────────── CallUser ──────────────────────────────

    [Fact]
    public async Task CallUser_WithValidTarget_SendsIncomingCallAndCreatesOffer()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        var hub = b.Build();

        await hub.CallUser(TargetId);

        // Offer created
        var offer = Assert.Single(b.Registry.SnapshotOffers());
        Assert.Equal(CallerId, offer.Caller.ConnectionId);
        Assert.Equal(TargetId, offer.Callee.ConnectionId);

        // Target received incoming call
        var targetProxy = b.ClientProxies[TargetId];
        targetProxy.Verify(
            p => p.incomingCall(It.Is<User>(u => u.Username == "Alice")),
            Times.Once);

        // Caller was NOT notified
        b.CallerProxy.Verify(p => p.callDeclined(It.IsAny<User>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CallUser_WhenTargetNotFound_SendsDeclinedToCaller()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        // Bob is NOT in the user list
        var hub = b.Build();

        await hub.CallUser("nonexistent");

        Assert.Empty(b.Registry.SnapshotOffers());
        b.CallerProxy.Verify(
            p => p.callDeclined(
                It.Is<User>(u => u.ConnectionId == "nonexistent"),
                "The user you called has left."),
            Times.Once);
    }

    [Fact]
    public async Task CallUser_WhenTargetIsInCall_SendsDeclined()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddCall(TargetId, "someone-else");
        b.AddCall(CallerId, "someone-own"); // M1: caller also busy → cannot join
        var hub = b.Build();

        await hub.CallUser(TargetId);

        Assert.Empty(b.Registry.SnapshotOffers());
        b.CallerProxy.Verify(
            p => p.callDeclined(
                It.IsAny<User>(),
                It.Is<string>(msg => msg.Contains("already in a call"))),
            Times.Once);
    }

    // ────────────────────────────── M1 mesh join ──────────────────────────────

    [Fact]
    public async Task CallUser_WhenTargetBusyAndCallerFree_JoinsTheCall()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddUser("Charlie", "conn-charlie");
        b.AddCall(TargetId, "conn-charlie"); // Bob + Charlie in a call
        var hub = b.Build();

        await hub.CallUser(TargetId);

        // Registry: Alice merged into the call
        var call = Assert.Single(b.Registry.SnapshotCalls());
        Assert.Contains(call.Users, u => u.ConnectionId == CallerId);

        // Existing members notified…
        b.ClientProxies[TargetId].Verify(p => p.callJoined(It.Is<User>(u => u.ConnectionId == CallerId)), Times.Once);
        b.ClientProxies["conn-charlie"].Verify(p => p.callJoined(It.Is<User>(u => u.ConnectionId == CallerId)), Times.Once);

        // …and the joiner learns whom to set up peers with.
        b.CallerProxy.Verify(
            p => p.callStarted(It.Is<List<User>>(m => m.Count == 2 &&
                m.Exists(u => u.ConnectionId == TargetId) &&
                m.Exists(u => u.ConnectionId == "conn-charlie"))),
            Times.Once);

        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task CallUser_WhenCallerNotInUserList_DoesNotCreateOffer()
    {
        // When the calling user is not in the user list, the hub does NOT send
        // an incomingCall notification NOR create an offer (the caller is unknown).
        var b = CreateHub(CallerId);
        b.AddUser("Bob", TargetId);
        var hub = b.Build();

        await hub.CallUser(TargetId);

        // No offer should be created since the caller is unknown
        Assert.Empty(b.Registry.SnapshotOffers());

        // Target does NOT receive incomingCall
        Assert.False(b.ClientProxies.ContainsKey(TargetId));
    }

    // ────────────────────────────── AnswerCall ──────────────────────────────

    [Fact]
    public async Task AnswerCall_Accept_CreatesCallAndNotifiesOriginalCaller()
    {
        var b = CreateHub(TargetId); // TargetId is the answerer
        b.AddUser("Alice", CallerId); // original caller
        b.AddUser("Bob", TargetId);   // answerer
        b.AddOffer(CallerId, TargetId);
        var hub = b.Build();

        // Bob (answerer) accepts Alice's call
        await hub.AnswerCall(true, CallerId);

        // UserCall created
        var call = Assert.Single(b.Registry.SnapshotCalls());
        Assert.Contains(call.Users, u => u.ConnectionId == CallerId);
        Assert.Contains(call.Users, u => u.ConnectionId == TargetId);

        // Offer removed
        Assert.Empty(b.Registry.SnapshotOffers());

        // Alice (original caller) notified
        var callerProxy = b.ClientProxies[CallerId];
        callerProxy.Verify(
            p => p.callAccepted(It.Is<User>(u => u.Username == "Bob")),
            Times.Once);

        // User list updated
        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task AnswerCall_Decline_SendsDeclinedToOriginalCaller()
    {
        var b = CreateHub(TargetId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddOffer(CallerId, TargetId);
        var hub = b.Build();

        await hub.AnswerCall(false, CallerId);

        Assert.Empty(b.Registry.SnapshotCalls());
        Assert.Empty(b.Registry.SnapshotOffers()); // A1: declined offers must not linger on the caller's cap

        var callerProxy = b.ClientProxies[CallerId];
        callerProxy.Verify(
            p => p.callDeclined(
                It.Is<User>(u => u.Username == "Bob"),
                It.Is<string>(msg => msg.Contains("did not accept"))),
            Times.Once);
    }

    [Fact]
    public async Task AnswerCall_WhenCallerLeft_SendsCallEnded()
    {
        var b = CreateHub(TargetId);
        b.AddUser("Bob", TargetId);
        // Alice (original caller) is NOT in the list anymore
        b.AddOffer(CallerId, TargetId);
        var hub = b.Build();

        await hub.AnswerCall(true, CallerId);

        Assert.Empty(b.Registry.SnapshotCalls());
        b.CallerProxy.Verify(
            p => p.callEnded(
                It.IsAny<User>(),
                It.Is<string>(msg => msg.Contains("has left"))),
            Times.Once);
    }

    [Fact]
    public async Task AnswerCall_WhenNoOfferExists_SendsCallEnded()
    {
        var b = CreateHub(TargetId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        // No offer created
        var hub = b.Build();

        await hub.AnswerCall(true, CallerId);

        Assert.Empty(b.Registry.SnapshotCalls());
        b.CallerProxy.Verify(
            p => p.callEnded(
                It.IsAny<User>(),
                It.Is<string>(msg => msg.Contains("hung up"))),
            Times.Once);
    }

    [Fact]
    public async Task AnswerCall_WhenOriginalCallerAlreadyInCall_SendsDeclined()
    {
        // The hub checks whether the ORIGINAL CALLER (targetUser) is in a call,
        // not the answerer. This test covers that existing code path.
        var b = CreateHub(TargetId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddOffer(CallerId, TargetId);
        // Alice (original caller) is already in a call with Charlie
        b.AddCall(CallerId, "conn-charlie");
        var hub = b.Build();

        await hub.AnswerCall(true, CallerId);

        // The new call should NOT be created
        Assert.Single(b.Registry.SnapshotCalls()); // Only the pre-existing Charlie call

        b.CallerProxy.Verify(
            p => p.callDeclined(
                It.IsAny<User>(),
                It.Is<string>(msg => msg.Contains("accept someone elses call"))),
            Times.Once);
    }

    [Fact]
    public async Task AnswerCall_WhenAnsweringUserNotFound_SendsCallEnded()
    {
        var b = CreateHub(CallerId);
        // Answering user not in list (Alice answers, but Bob isn't in the list)
        b.AddUser("Alice", CallerId);
        b.AddOffer(CallerId, TargetId);
        var hub = b.Build();

        await hub.AnswerCall(true, TargetId);

        Assert.Empty(b.Registry.SnapshotCalls());
        // Hub sends callEnded because the other party has left
        b.CallerProxy.Verify(
            p => p.callEnded(
                It.IsAny<User>(),
                It.Is<string>(msg => msg.Contains("has left"))),
            Times.Once);
    }

    // ────────────────────────────── HangUp ──────────────────────────────

    [Fact]
    public async Task HangUp_WhenInCall_EndsCallAndNotifiesPeer()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddCall(CallerId, TargetId);
        var hub = b.Build();

        await hub.HangUp();

        // Call removed
        Assert.Empty(b.Registry.SnapshotCalls());

        // Peer notified
        var targetProxy = b.ClientProxies[TargetId];
        targetProxy.Verify(
            p => p.callEnded(
                It.Is<User>(u => u.Username == "Alice"),
                It.Is<string>(msg => msg.Contains("hung up"))),
            Times.Once);

        // User list updated
        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task HangUp_WhenNotInCall_RemovesOffersOnly()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddOffer(CallerId, TargetId);
        var hub = b.Build();

        await hub.HangUp();

        // Offers cleaned up
        Assert.Empty(b.Registry.SnapshotOffers());
        // No calls to clean up
        Assert.Empty(b.Registry.SnapshotCalls());

        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.Once);
    }

    [Fact]
    public async Task HangUp_WhenUserNotFound_DoesNothing()
    {
        var b = CreateHub(CallerId);
        var hub = b.Build();

        // No users at all — should not throw
        var ex = await Record.ExceptionAsync(() => hub.HangUp());
        Assert.Null(ex);

        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.Never);
    }

    [Fact]
    public async Task HangUp_RemovesAllOffersInitiatedByCaller()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddOffer(CallerId, TargetId);
        b.AddOffer(CallerId, "conn-charlie"); // second offer from Alice
        var hub = b.Build();

        await hub.HangUp();

        Assert.Empty(b.Registry.SnapshotOffers());
    }

    // ────────────────────────────── SendSignal ──────────────────────────────

    [Fact]
    public async Task SendSignal_WhenInSameCall_ForwardsSignalToTarget()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddCall(CallerId, TargetId);
        var hub = b.Build();

        await hub.SendSignal("SDP_OFFER", TargetId);

        var targetProxy = b.ClientProxies[TargetId];
        targetProxy.Verify(
            p => p.receiveSignal(
                It.Is<User>(u => u.Username == "Alice"),
                "SDP_OFFER"),
            Times.Once);
    }

    [Fact]
    public async Task SendSignal_WhenNotInCall_DoesNotForward()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        // No active call between them
        var hub = b.Build();

        await hub.SendSignal("SDP_OFFER", TargetId);

        // Target should NOT receive signal
        Assert.False(b.ClientProxies.ContainsKey(TargetId));
    }

    [Fact]
    public async Task SendSignal_WhenTargetNotInSameCall_DoesNotForward()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddUser("Charlie", "conn-charlie");
        b.AddCall(CallerId, "conn-charlie"); // Alice is in call with Charlie, not Bob
        var hub = b.Build();

        await hub.SendSignal("SDP_OFFER", TargetId);

        Assert.False(b.ClientProxies.ContainsKey(TargetId));
    }

    [Fact]
    public async Task SendSignal_WhenSenderNotInUserList_DoesNothing()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Bob", TargetId);
        b.AddCall(CallerId, TargetId); // call exists but Alice not in user list
        var hub = b.Build();

        await hub.SendSignal("SDP_OFFER", TargetId);

        Assert.False(b.ClientProxies.ContainsKey(TargetId));
    }

    // ────────────────────────────── OnDisconnectedAsync ─────────────────────

    [Fact]
    public async Task OnDisconnectedAsync_HangsUpAndRemovesUser()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        b.AddUser("Bob", TargetId);
        b.AddCall(CallerId, TargetId);
        var hub = b.Build();

        await hub.OnDisconnectedAsync(null);

        // User removed from list
        Assert.DoesNotContain(b.Registry.SnapshotUsers(), u => u.ConnectionId == CallerId);

        // Call cleaned up
        Assert.Empty(b.Registry.SnapshotCalls());

        // Peer notified
        var targetProxy = b.ClientProxies[TargetId];
        targetProxy.Verify(
            p => p.callEnded(
                It.IsAny<User>(),
                It.Is<string>(msg => msg.Contains("hung up"))),
            Times.Once);

        // User list broadcast
        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.AtLeastOnce);
    }

    [Fact]
    public async Task OnDisconnectedAsync_WhenNotInCall_StillRemovesUser()
    {
        var b = CreateHub(CallerId);
        b.AddUser("Alice", CallerId);
        var hub = b.Build();

        await hub.OnDisconnectedAsync(null);

        Assert.Empty(b.Registry.SnapshotUsers());
        b.BroadcasterMock.Verify(x => x.NotifyChanged(), Times.AtLeastOnce);
    }

    // ────────────────────────────── N9 rooms ──────────────────────────────

    [Fact]
    public async Task Join_FullSyncIsScopedToTheUserRoom()
    {
        var b = CreateHub(CallerId);
        // Someone already sits in another room.
        b.Registry.AddUser(new User { Username = "Zoe", ConnectionId = "conn-zoe", Room = "Lounge" });
        var hub = b.Build();

        await hub.Join("Alice", "Main");

        b.CallerProxy.Verify(
            p => p.updateUserList(It.Is<List<User>>(
                l => l.Count == 1 && l[0].ConnectionId == CallerId && l[0].Room == "Main")),
            Times.Once);
    }

    [Fact]
    public async Task CallUser_AcrossRooms_IsDeclined()
    {
        var b = CreateHub(CallerId);
        b.Registry.AddUser(new User { Username = "Alice", ConnectionId = CallerId, Room = "Main" });
        b.Registry.AddUser(new User { Username = "Bob", ConnectionId = TargetId, Room = "Lounge" });
        var hub = b.Build();

        await hub.CallUser(TargetId);

        Assert.Empty(b.Registry.SnapshotOffers());
        b.CallerProxy.Verify(
            p => p.callDeclined(It.IsAny<User>(), It.Is<string>(m => m.Contains("different room"))),
            Times.Once);
    }
}
