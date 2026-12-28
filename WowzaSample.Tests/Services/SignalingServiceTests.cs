using Microsoft.JSInterop;
using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>
/// F2 lesson: the C# ↔ bridge parameter shape is itself a contract —
/// RejoinAsync dropping the room argument was invisible to every other suite.
/// These tests pin the exact module invocations SignalingService performs.
/// </summary>
public class SignalingServiceTests
{
    // ── Recording doubles for the ES-module bridge ────────────────────────

    internal sealed class BridgeModule : IJSObjectReference
    {
        public List<(string Id, object?[] Args)> Calls { get; } = [];
        public Dictionary<string, object?> Returns { get; } = [];

        // The analyzer's BL0010, BL0016 (object-return) is about real interop, not this
        // recording double.
#pragma warning disable BL0010, BL0016
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            args ??= [];
            Calls.Add((identifier, args));
            var result = Returns.TryGetValue(identifier, out var r) ? r : default;
            return new ValueTask<TValue>(result is TValue tv ? tv : default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);

        // Present for whichever surface this framework version declares.
        public ValueTask<object?> InvokeAsync(string identifier, Type? returnType, CancellationToken ct = default, object?[]? args = null)
            => new(InvokeAsync<object?>(identifier, args).AsTask().GetAwaiter().GetResult());
#pragma warning restore BL0010, BL0016

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class BridgeRuntime : IJSRuntime
    {
        public BridgeModule Module { get; } = new();

#pragma warning disable BL0010, BL0016
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => new(identifier == "import" && Module is TValue m ? m : default!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);

        public ValueTask<object?> InvokeAsync(string identifier, Type? returnType, CancellationToken ct = default, object?[]? args = null)
            => new(InvokeAsync<object?>(identifier, args).AsTask().GetAwaiter().GetResult());
#pragma warning restore BL0010, BL0016
    }

    private static (SignalingService Svc, BridgeModule Module) Create(string? startConnectionId = "conn-9")
    {
        var js = new BridgeRuntime();
        js.Module.Returns["start"] = startConnectionId;
        return (new SignalingService(js), js.Module);
    }

    // ── Contract: exact module arguments ──────────────────────────────────

    [Fact]
    public async Task StartAsync_InvokesStartWithUrlRefUsernameAndRoom()
    {
        var (svc, module) = Create();

        await svc.StartAsync("https://host/Hubs/WebRTCHub", "alice", "Lounge");

        var (id, args) = module.Calls.Single(c => c.Id == "start");
        Assert.Equal(4, args.Length);
        Assert.Equal("https://host/Hubs/WebRTCHub", args[0]);
        Assert.IsType<DotNetObjectReference<SignalingService>>(args[1]);
        Assert.Equal("alice", args[2]);
        Assert.Equal("Lounge", args[3]);
        Assert.Equal("conn-9", svc.MyConnectionId);
    }

    [Fact]
    public async Task StartAsync_EmptyConnectionIdMeansRejected_StopsConnectionAndThrows()
    {
        var (svc, module) = Create(startConnectionId: "");

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartAsync("/hub", "alice", "Main"));

        Assert.Contains(module.Calls, c => c.Id == "stop"); // no orphan live connection
        Assert.Null(svc.MyConnectionId);
    }

    [Fact]
    public async Task RejoinAsync_CarriesTheRoom_JoinWasGivenAtStart()
    {
        // F2 regression guard: a Main-defaulted rejoin silently moved
        // non-Main users between lobby rooms after every reconnect.
        var (svc, module) = Create();
        await svc.StartAsync("/hub", "alice", "Lounge");
        module.Calls.Clear();

        await svc.RejoinAsync();

        var call = Assert.Single(module.Calls, c => c.Id == "invoke");
        Assert.Equal(new object?[] { "Join", "alice", "Lounge" }, call.Args);
    }

    [Fact]
    public async Task RpcWrappers_ForwardExactHubArguments()
    {
        var (svc, module) = Create();
        await svc.StartAsync("/hub", "alice", "Main");
        module.Calls.Clear();

        await svc.CallUserAsync("conn-b");
        await svc.AnswerCallAsync(true, "conn-a");
        await svc.HangUpAsync();
        await svc.SendSignalAsync("{\"type\":\"offer\"}", "conn-b");

        var invokes = module.Calls.Where(c => c.Id == "invoke").Select(c => c.Args).ToList();
        Assert.Contains(new object?[] { "CallUser", "conn-b" }, invokes, ListComparer);
        Assert.Contains(new object?[] { "AnswerCall", true, "conn-a" }, invokes, ListComparer);
        Assert.Contains(new object?[] { "HangUp", null }, invokes, ListComparer); // #13: explicit null quality
        Assert.Contains(new object?[] { "SendSignal", "{\"type\":\"offer\"}", "conn-b" }, invokes, ListComparer);
    }

    private static readonly SequenceComparer ListComparer = new();

    private sealed class SequenceComparer : IEqualityComparer<object?[]>
    {
        public bool Equals(object?[]? x, object?[]? y) =>
            x is not null && y is not null && x.Length == y.Length && x.SequenceEqual(y);

        public int GetHashCode(object?[] obj) =>
            obj.Aggregate(0, (h, i) => HashCode.Combine(h, i));
    }

    [Fact]
    public async Task DisposeAsync_StartedConnection_StopsIt()
    {
        var (svc, module) = Create();
        await svc.StartAsync("/hub", "alice", "Main");
        module.Calls.Clear();

        await svc.DisposeAsync();

        Assert.Contains(module.Calls, c => c.Id == "stop");
    }
}
