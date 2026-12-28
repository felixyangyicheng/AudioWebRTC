using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WowzaSample.Hubs;
using WowzaSample.Models;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>CDR: SQLite writer round-trip + no-op sink + hub integration.</summary>
public class CdrServiceTests
{
    [Fact]
    public async Task SqliteWriter_RoundTripsRecentCalls()
    {
        var file = Path.Combine(Path.GetTempPath(), $"cdrtest-{Guid.NewGuid():N}.db");
        try
        {
            var writer = new CdrServiceFactoryProbe(file).Writer;

            var started = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
            await writer.WriteAsync(new CallRecord(["Alice", "Bob"], started, started.AddSeconds(95), "hangup",
                """{"avgRttMs":42,"legs":1}""")); // #13 quality column + legacy upgrade
            await writer.WriteAsync(new CallRecord(["Carol", "Dave", "Eve"], started.AddMinutes(1), started.AddMinutes(2), "disconnect"));

            var recent = await writer.RecentAsync();
            Assert.Equal(2, recent.Count);
            // newest first
            Assert.Equal(["Carol", "Dave", "Eve"], recent[0].ParticipantNames);
            Assert.Equal("disconnect", recent[0].EndReason);
            Assert.Equal(60, recent[0].DurationSeconds, 1);
            Assert.Equal(["Alice", "Bob"], recent[1].ParticipantNames);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task DisabledWriter_IsNoOp()
    {
        var writer = CdrService.Create(null, null, NullLoggerFactory.Instance.CreateLogger("test"));
        var started = DateTime.UtcNow;
        await writer.WriteAsync(new CallRecord(["A"], started, started, "hangup"));
        Assert.Empty(await writer.RecentAsync());
    }

    // N1: PostgreSQL round-trip, enabled via CDR_POSTGRES_CONNECTION (CI provides it).
    [Fact]
    public async Task PostgresWriter_RoundTrips_WhenConfigured()
    {
        var conn = Environment.GetEnvironmentVariable("CDR_POSTGRES_CONNECTION");
        if (string.IsNullOrWhiteSpace(conn))
        {
            return; // suite not available locally
        }

        var table = $"cdr_test_{Guid.NewGuid():N}".Replace('-', '_');
        await using (var writer = new PostgresCdrWriter(conn, NullLoggerFactory.Instance.CreateLogger("pg"), table))
        {
            var started = new DateTime(2026, 12, 26, 11, 0, 0, DateTimeKind.Utc);
            await writer.WriteAsync(new CallRecord(["Alice", "Bob"], started, started.AddSeconds(42), "hangup"));

            var recent = await writer.RecentAsync();
            Assert.Single(recent);
            Assert.Equal(["Alice", "Bob"], recent[0].ParticipantNames);
            Assert.Equal(42, recent[0].DurationSeconds, 1);
            Assert.Equal("hangup", recent[0].EndReason);
        }
    }

    private sealed class CdrServiceFactoryProbe(string file)
    {
        public ICdrWriter Writer { get; } =
            CdrService.Create(file, null, NullLoggerFactory.Instance.CreateLogger("probe"));
    }
}

/// <summary>CDR hook inside the hub: exactly one record per destroyed call.</summary>
public class HubCdrTests
{
    private const string CallerId = "conn-caller";
    private const string TargetId = "conn-target";

    [Fact]
    public async Task HangUp_WritesOneRecord_WhenCallDestroyed()
    {
        var registry = new CallRegistry();
        var cdr = new Moq.Mock<ICdrWriter>();
        var hub = TestHubFactory.Create(registry, cdr.Object, CallerId);

        var alice = new User { Username = "Alice", ConnectionId = CallerId };
        var bob = new User { Username = "Bob", ConnectionId = TargetId };
        registry.AddUser(alice);
        registry.AddUser(bob);
        Assert.True(registry.TryStartCall(alice, bob));

        await hub.HangUp();

        cdr.Verify(w => w.WriteAsync(It.Is<CallRecord>(r =>
            r.EndReason == "hangup" &&
            r.Participants.Count == 2 &&
            (r.EndedUtc - r.StartedUtc).TotalSeconds >= 0 &&
            (r.EndedUtc - r.StartedUtc).TotalSeconds < 60)), Times.Once);
    }

    [Fact]
    public async Task HangUp_PersistsTheClientsQualitySummary()
    {
        var registry = new CallRegistry();
        var cdr = new Moq.Mock<ICdrWriter>();
        var hub = TestHubFactory.Create(registry, cdr.Object, CallerId);

        var alice = new User { Username = "Alice", ConnectionId = CallerId };
        var bob = new User { Username = "Bob", ConnectionId = TargetId };
        registry.AddUser(alice);
        registry.AddUser(bob);
        Assert.True(registry.TryStartCall(alice, bob));

        const string quality = """{"legs":1,"avgRttMs":40,"maxLossPct":0.5,"avgKbps":29}""";
        await hub.HangUp(quality); // #13

        cdr.Verify(w => w.WriteAsync(It.Is<CallRecord>(r => r.QualityJson == quality)), Times.Once);
    }

    [Fact]
    public async Task HangUp_WritesNothing_WhenNoCallActive()
    {
        var registry = new CallRegistry();
        var cdr = new Moq.Mock<ICdrWriter>();
        var hub = TestHubFactory.Create(registry, cdr.Object, CallerId);

        registry.AddUser(new User { Username = "Alice", ConnectionId = CallerId });

        await hub.HangUp();

        cdr.Verify(w => w.WriteAsync(It.IsAny<CallRecord>()), Times.Never);
    }
}

internal static class TestHubFactory
{
    public static WebRTCHub Create(CallRegistry registry, ICdrWriter cdr, string connectionId)
    {
        var clients = new Mock<Microsoft.AspNetCore.SignalR.IHubCallerClients<IWebRTCHub>>();
        clients.Setup(c => c.Caller).Returns(new Mock<IWebRTCHub>().Object);
        clients.Setup(c => c.Client(It.IsAny<string>()))
            .Returns<string>(_ => new Mock<IWebRTCHub>().Object);

        var context = new Mock<Microsoft.AspNetCore.SignalR.HubCallerContext>();
        context.Setup(c => c.ConnectionId).Returns(connectionId);

        return new WebRTCHub(
            registry,
            new Mock<IUserListBroadcaster>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebRTCHub>.Instance,
            cdr)
        {
            Clients = clients.Object,
            Context = context.Object,
        };
    }
}
