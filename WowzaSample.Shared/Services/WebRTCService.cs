using Microsoft.JSInterop;

namespace WowzaSample.Services;

/// <summary>
/// C# wrapper around the browser WebRTC APIs, invoked through the
/// <c>/Scripts/webrtcInterop.js</c> ES module (imported once per circuit).
/// All real WebRTC work happens in the JS module.
/// </summary>
public class WebRTCService : IMediaBridge
{
    private const string ModulePath = "/Scripts/webrtcInterop.js";

    private readonly IJSRuntime _js;
    private IJSObjectReference? _module;
    private DotNetObjectReference<WebRTCService>? _dotNetRef;
    private bool _initialized;

    /// <summary>Fires when a new ICE candidate is available for a partner.</summary>
    public event Func<string, string?, Task>? OnIceCandidate;

    /// <summary>Fires when a peer connection changes its connection state (R2).</summary>
    public event Func<string, string, Task>? OnPeerState;

    /// <summary>Fires when the bridge negotiates a new local description (offer/answer) that must be relayed (T1).</summary>
    public event Func<string, string, Task>? OnLocalDescription;

    /// <summary>#15: M/H shortcuts reported by the bridge.</summary>
    public event Action<string>? OnHotkey;

    public WebRTCService(IJSRuntime js)
    {
        _js = js;
    }

    /// <summary>Initialize the JS bridge and register .NET callbacks.</summary>
    public async Task InitializeAsync()
    {
        if (_initialized) return;

        var module = await ModuleAsync();
        _dotNetRef = DotNetObjectReference.Create(this);
        await module.InvokeVoidSafeAsync("setDotNetRef", _dotNetRef);
        await module.InvokeVoidSafeAsync("bindHotkeys", _dotNetRef); // #15
        _initialized = true;
    }

    /// <summary>Request user audio media. Returns the audio device label.</summary>
    public async Task<string> GetUserMediaAsync()
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<string>("getUserMedia") ?? "Unknown";
    }

    /// <summary>Stop and release the local media stream.</summary>
    public async Task StopLocalStreamAsync()
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("stopLocalStream");
    }

    /// <summary>Toggle microphone mute. Returns true if now muted.</summary>
    public async Task<bool> ToggleMuteAsync()
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<bool>("toggleMute");
    }

    /// <summary>Play incoming call ringtone.</summary>
    public async Task PlayRingtoneAsync()
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("playRingtone");
    }

    /// <summary>Stop the ringtone.</summary>
    public async Task StopRingtoneAsync()
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("stopRingtone");
    }

    /// <summary>Create an RTCPeerConnection for a partner (T1: polite role for perfect negotiation).</summary>
    public async Task CreatePeerConnectionAsync(string partnerId, bool polite)
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("createPeerConnection", partnerId, polite);
    }

    /// <summary>Apply the remote SDP description.</summary>
    public async Task SetRemoteDescriptionAsync(string partnerId, string sdpJson)
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("setRemoteDescription", partnerId, sdpJson);
    }

    /// <summary>Add a remote ICE candidate (null = end of candidates).</summary>
    public async Task AddIceCandidateAsync(string partnerId, string? candidateJson)
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("addIceCandidate", partnerId, candidateJson);
    }

    /// <summary>Close the peer connection for a partner.</summary>
    public async Task CloseConnectionAsync(string partnerId)
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("closeConnection", partnerId);
    }

    /// <summary>Close all peer connections.</summary>
    public async Task CloseAllConnectionsAsync()
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("closeAllConnections");
    }

    /// <summary>Set the browser tab title.</summary>
    public async Task SetTitleAsync(string title)
    {
        var module = await ModuleAsync();
        await module.InvokeVoidSafeAsync("setTitle", title);
    }

    // ── Callbacks from JavaScript ──

    /// <summary>Called by JS when an ICE candidate is gathered or gathering completes (null).</summary>
    [JSInvokable("OnIceCandidate")]
    public async Task OnIceCandidateFromJS(string partnerId, string? candidateJson)
    {
        if (OnIceCandidate != null)
            await OnIceCandidate.Invoke(partnerId, candidateJson);
    }

    /// <summary>Called by JS on RTCPeerConnection.connectionstatechange (R2).</summary>
    [JSInvokable("OnPeerState")]
    public async Task OnPeerStateFromJS(string partnerId, string state)
    {
        if (OnPeerState != null)
            await OnPeerState.Invoke(partnerId, state);
    }

    /// <summary>Called by JS when perfect negotiation produced a new local description (T1); relay it over the hub.</summary>
    [JSInvokable("OnLocalDescription")]
    public async Task OnLocalDescriptionFromJS(string partnerId, string descriptionJson)
    {
        if (OnLocalDescription != null)
            await OnLocalDescription.Invoke(partnerId, descriptionJson);
    }

    /// <summary>Called by JS on a global M/H keydown (#15).</summary>
    [JSInvokable("OnHotkey")]
    public void OnHotkeyFromJS(string key) => OnHotkey?.Invoke(key);

    /// <summary>R4 E2EE: the bridge reports a leg's crypto state.</summary>
    public event Action<string, bool>? OnChatCrypto;

    [JSInvokable("OnChatCrypto")]
    public void OnChatCryptoFromJS(string partnerId, bool engaged) => OnChatCrypto?.Invoke(partnerId, engaged);

    // ── C1: chat DataChannel ──

    /// <summary>Fires when a chat line arrives from a partner.</summary>
    public event Func<string, string, Task>? OnChat;

    /// <summary>Send a chat line to a partner over the P2P DataChannel.</summary>
    public async Task<bool> SendChatAsync(string partnerId, string text)
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<bool>("sendChat", partnerId, text);
    }

    /// <summary>#12: send a typing hint frame to one partner.</summary>
    public async Task<bool> SendTypingAsync(string partnerId)
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<bool>("sendTyping", partnerId);
    }

    /// <summary>Called by JS when a chat DataChannel receives a message (C1).</summary>
    [JSInvokable("OnChat")]
    public async Task OnChatFromJS(string partnerId, string text)
    {
        if (OnChat != null)
            await OnChat.Invoke(partnerId, text);
    }

    // ── W1: Wowza WHIP ingest ──

    /// <summary>Publish the local stream to the Wowza WHIP endpoint (URL from window.appConfig).</summary>
    public async Task<bool> WhipPublishAsync()
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<bool>("whipPublish");
    }

    /// <summary>Stop the WHIP publish session.</summary>
    public async Task WhipStopAsync()
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("whipStop");
    }

    /// <summary>Raised when a live WHIP publish died inside the bridge.</summary>
    public event Action? OnWhipStopped;

    /// <summary>Called by JS when the WHIP peer connection fails or closes (state sync).</summary>
    [JSInvokable("OnWhipState")]
    public Task OnWhipStateFromJS(string state)
    {
        if (state == "stopped")
        {
            OnWhipStopped?.Invoke();
        }

        return Task.CompletedTask;
    }

    /// <summary>N6/C15: whole-conference quality JSON from the bridge ([{partnerId,…}]).</summary>
    public async Task<string?> GetPeerStatsAllJsonAsync(string partnerIdsJson)
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<string>("peerStatsAll", partnerIdsJson);
    }

    // ── N10: screen sharing ──

    /// <summary>Prompt for a display and share it over every live peer leg.</summary>
    public async Task<bool> StartShareAsync()
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<bool>("startShare");
    }

    /// <summary>Stop sharing the display.</summary>
    public async Task StopShareAsync()
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("stopShare");
    }

    // ── Helpers ──

    private async ValueTask<IJSObjectReference> ModuleAsync()
    {
        return _module ??= await _js.InvokeSafeAsync<IJSObjectReference>("import", ModulePath)
            ?? throw new InvalidOperationException("JS runtime disconnected while loading the WebRTC bridge.");
    }

    private async ValueTask<IJSObjectReference> EnsureInitializedAsync()
    {
        var module = await ModuleAsync();
        if (!_initialized)
            await InitializeAsync();
        return module;
    }

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            if (_initialized)
            {
                // Detach BEFORE teardown so late pc callbacks (close events
                // arriving after the reference dies) hit the JS null-guard
                // instead of invoking onto a disposed DotNetObjectReference.
                await _module.InvokeVoidSafeAsync("setDotNetRef", new object?[] { null });
                await _module.InvokeVoidSafeAsync("closeAllConnections");
                await _module.InvokeVoidSafeAsync("stopLocalStream");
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
