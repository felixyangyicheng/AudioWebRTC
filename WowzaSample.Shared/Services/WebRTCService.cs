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

    /// <summary>Check if microphone is muted.</summary>
    public async Task<bool> IsMutedAsync()
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<bool>("isMuted");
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

    /// <summary>Create an RTCPeerConnection for a partner.</summary>
    public async Task CreatePeerConnectionAsync(string partnerId)
    {
        var module = await EnsureInitializedAsync();
        await module.InvokeVoidSafeAsync("createPeerConnection", partnerId);
    }

    /// <summary>Create an SDP offer for the partner.</summary>
    public async Task<string> CreateOfferAsync(string partnerId)
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<string>("createOffer", partnerId)
            ?? throw new InvalidOperationException("JS runtime disconnected while creating offer.");
    }

    /// <summary>Create an SDP answer for the partner.</summary>
    public async Task<string> CreateAnswerAsync(string partnerId)
    {
        var module = await EnsureInitializedAsync();
        return await module.InvokeSafeAsync<string>("createAnswer", partnerId)
            ?? throw new InvalidOperationException("JS runtime disconnected while creating answer.");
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
