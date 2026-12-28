using Microsoft.JSInterop;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Manages signaling with WebRTCHub via a browser-side SignalR connection,
/// driven through the <c>/Scripts/signalingBridge.js</c> ES module (imported
/// once per circuit). Each hub callback is forwarded from JS → .NET via a
/// DotNetObjectReference. No server-side WebSocket — eliminates per-user
/// server→localhost connections.
/// </summary>
public class SignalingService : ISignaling
{
    private const string ModulePath = "/Scripts/signalingBridge.js";

    private readonly IJSRuntime _js;
    private IJSObjectReference? _module;
    private DotNetObjectReference<SignalingService>? _dotNetRef;
    private bool _started;
    // FIX (N9): remembered so a post-reconnect Rejoin lands in the SAME room
    // (the hub Join defaults a missing room to "Main").
    private string _room = "Main";

    public string? MyConnectionId { get; private set; }
    public string? MyUsername { get; private set; }

    // Hub → client callbacks
    public event Func<List<User>, Task>? OnUserListUpdated;
    public event Func<User, Task>? OnUserJoined;
    public event Func<string, Task>? OnUserLeft;
    public event Func<string, bool, Task>? OnUserBusy;
    public event Func<User, Task>? OnIncomingCall;
    public event Func<List<User>, Task>? OnCallStarted;
    public event Func<User, Task>? OnCallJoined;
    public event Func<User, string, Task>? OnCallDeclined;
    public event Func<User, Task>? OnCallAccepted;
    public event Func<User, string, Task>? OnCallEnded;
    public event Func<User, string, Task>? OnSignalReceived;

    // Connection state callbacks
    public event Func<string, Task>? OnReconnecting;
    public event Func<string, Task>? OnReconnected;
    public event Func<string, Task>? OnDisconnected;
    public event Func<string, Task>? OnServerShutdown; // #10

    public SignalingService(IJSRuntime js)
    {
        _js = js;
    }

    /// <summary>Start the browser-side SignalR connection and join the hub.</summary>
    public async Task StartAsync(string hubUrl, string username, string room = "Main")
    {
        if (_started) return;

        MyUsername = username;
        _room = string.IsNullOrWhiteSpace(room) ? "Main" : room.Trim();
        // E26: created once and REUSED across leave/re-join cycles (disposing
        // it mid-teardown would race the bridge's onclose → OnDisconnected).
        _dotNetRef ??= DotNetObjectReference.Create(this);

        var module = await ModuleAsync();
        var connectionId = await module.InvokeSafeAsync<string>(
            "start", hubUrl, _dotNetRef, username, room);

        if (connectionId is null)
        {
            throw new InvalidOperationException("JS runtime disconnected while starting signaling.");
        }

        if (connectionId.Length == 0)
        {
            // The hub REJECTED the join (S3 lobby full / T backend down) and the
            // human-readable reason arrived via callDeclined. Close the fresh
            // connection (otherwise it leaks) and fail the start so the UI can
            // retry instead of showing "Connected" for a user nobody sees.
            await module.InvokeVoidSafeAsync("stop");
            throw new InvalidOperationException(
                "The signaling server declined the join (lobby full or unavailable).");
        }

        MyConnectionId = connectionId;
        _started = true;
    }

    // ── Client → Server RPCs (forwarded through the JS bridge) ──

    public async Task CallUserAsync(string targetConnectionId)
    {
        var module = await ModuleAsync();
        await module.InvokeVoidSafeAsync("invoke", "CallUser", targetConnectionId);
    }

    public async Task AnswerCallAsync(bool accept, string callerConnectionId)
    {
        var module = await ModuleAsync();
        await module.InvokeVoidSafeAsync("invoke", "AnswerCall", accept, callerConnectionId);
    }

    public async Task HangUpAsync(string? qualityJson = null)
    {
        var module = await ModuleAsync();
        await module.InvokeVoidSafeAsync("invoke", "HangUp", (object?)qualityJson);
    }

    /// <summary>Re-join the hub after a reconnection to restore user state.</summary>
    public async Task RejoinAsync()
    {
        if (MyUsername != null)
        {
            var module = await ModuleAsync();
            await module.InvokeVoidSafeAsync("invoke", "Join", MyUsername, _room);
        }
    }

    /// <summary>E26: graceful lobby exit — the JS bridge stops the connection
    /// (stopRequested suppresses its cold-reconnect backoff) so the hub sees a
    /// normal disconnect; StartAsync can run again afterwards.</summary>
    public async Task LeaveAsync()
    {
        var module = await ModuleAsync();
        await module.InvokeVoidSafeAsync("stop");
        _started = false;
        MyConnectionId = null;
    }

    public async Task SendSignalAsync(string signal, string targetConnectionId)
    {
        var module = await ModuleAsync();
        await module.InvokeVoidSafeAsync("invoke", "SendSignal", signal, targetConnectionId);
    }

    /// <summary>CDR: pull the most recent completed calls from the hub.</summary>
    public async Task<List<CallSummary>> GetRecentCallsAsync()
    {
        var module = await ModuleAsync();
        return await module.InvokeSafeAsync<List<CallSummary>>("invoke", "GetRecentCalls") ?? [];
    }

    // ── JS → .NET Callbacks (invoked by signalingBridge.js) ──

    [JSInvokable("OnUserListUpdated")]
    public async Task OnUserListUpdatedFromJS(List<User> users)
    {
        if (OnUserListUpdated != null)
            await OnUserListUpdated.Invoke(users);
    }

    [JSInvokable("OnUserJoined")]
    public async Task OnUserJoinedFromJS(User user)
    {
        if (OnUserJoined != null)
            await OnUserJoined.Invoke(user);
    }

    [JSInvokable("OnUserLeft")]
    public async Task OnUserLeftFromJS(string connectionId)
    {
        if (OnUserLeft != null)
            await OnUserLeft.Invoke(connectionId);
    }

    [JSInvokable("OnUserBusy")]
    public async Task OnUserBusyFromJS(string connectionId, bool inCall)
    {
        if (OnUserBusy != null)
            await OnUserBusy.Invoke(connectionId, inCall);
    }

    [JSInvokable("OnIncomingCall")]
    public async Task OnIncomingCallFromJS(User caller)
    {
        if (OnIncomingCall != null)
            await OnIncomingCall.Invoke(caller);
    }

    [JSInvokable("OnCallStarted")]
    public async Task OnCallStartedFromJS(List<User> members)
    {
        if (OnCallStarted != null)
            await OnCallStarted.Invoke(members);
    }

    [JSInvokable("OnCallJoined")]
    public async Task OnCallJoinedFromJS(User joiner)
    {
        if (OnCallJoined != null)
            await OnCallJoined.Invoke(joiner);
    }

    [JSInvokable("OnCallAccepted")]
    public async Task OnCallAcceptedFromJS(User user)
    {
        if (OnCallAccepted != null)
            await OnCallAccepted.Invoke(user);
    }

    [JSInvokable("OnCallDeclined")]
    public async Task OnCallDeclinedFromJS(User user, string reason)
    {
        if (OnCallDeclined != null)
            await OnCallDeclined.Invoke(user, reason);
    }

    [JSInvokable("OnCallEnded")]
    public async Task OnCallEndedFromJS(User user, string reason)
    {
        if (OnCallEnded != null)
            await OnCallEnded.Invoke(user, reason);
    }

    [JSInvokable("OnSignalReceived")]
    public async Task OnSignalReceivedFromJS(User user, string signal)
    {
        if (OnSignalReceived != null)
            await OnSignalReceived.Invoke(user, signal);
    }

    [JSInvokable("OnReconnecting")]
    public async Task OnReconnectingFromJS(string error)
    {
        if (OnReconnecting != null)
            await OnReconnecting.Invoke(error);
    }

    [JSInvokable("OnReconnected")]
    public async Task OnReconnectedFromJS(string connectionId)
    {
        MyConnectionId = connectionId;
        _started = true; // R4: bridge cold-reconnects after a server restart;
                         // mark started so disposal stops the live connection.
        if (OnReconnected != null)
            await OnReconnected.Invoke(connectionId);
    }

    [JSInvokable("OnDisconnected")]
    public async Task OnDisconnectedFromJS(string error)
    {
        _started = false;
        if (OnDisconnected != null)
            await OnDisconnected.Invoke(error);
    }

    [JSInvokable("OnServerShutdown")]
    public async Task OnServerShutdownFromJS(string reason)
    {
        if (OnServerShutdown != null)
            await OnServerShutdown.Invoke(reason);
    }

    // ── Disposal ──

    private async ValueTask<IJSObjectReference> ModuleAsync()
    {
        return _module ??= await _js.InvokeSafeAsync<IJSObjectReference>("import", ModulePath)
            ?? throw new InvalidOperationException("JS runtime disconnected while loading the signaling bridge.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            if (_started)
            {
                await _module.InvokeVoidSafeAsync("stop");
                _started = false;
            }

            _dotNetRef?.Dispose();

            var module = _module;
            _module = null;
            try
            {
                await module.DisposeAsync();
            }
            catch (JSDisconnectedException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
