using Microsoft.JSInterop;

namespace WowzaSample.Services;

/// <summary>
/// Central wrappers for JS interop. The .NET 11 analyzer (BL0016) requires every
/// interop call to be guarded for circuit disconnects; routing all calls through
/// these helpers keeps the components/services warning-free and makes teardown
/// races (user closes the tab mid-call) degrade gracefully instead of throwing.
/// </summary>
public static class JsInteropGuard
{
    /// <summary>Invoke a void JS function, swallowing disconnect/cancellation races.</summary>
    public static async Task InvokeVoidSafeAsync(this IJSRuntime js, string identifier, params object?[]? args)
    {
        try
        {
            await js.InvokeVoidAsync(identifier, args);
        }
        catch (JSDisconnectedException)
        {
            // Circuit ended (tab closed / navigation); nothing left to do.
        }
        catch (OperationCanceledException)
        {
            // Interop cancelled during prerender/dispose.
        }
    }

    /// <summary>Invoke a JS function and return its value, or default(TValue) when the circuit is gone.</summary>
    public static async Task<TValue?> InvokeSafeAsync<TValue>(this IJSRuntime js, string identifier, params object?[]? args)
    {
        try
        {
            return await js.InvokeAsync<TValue>(identifier, args);
        }
        catch (JSDisconnectedException)
        {
            return default;
        }
        catch (OperationCanceledException)
        {
            return default;
        }
    }

    /// <summary>Invoke a method on an imported JS module, swallowing disconnect/cancellation races.</summary>
    public static async Task InvokeVoidSafeAsync(this IJSObjectReference module, string identifier, params object?[]? args)
    {
        try
        {
            await module.InvokeVoidAsync(identifier, args);
        }
        catch (JSDisconnectedException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Invoke a method on an imported JS module; default(TValue) when the circuit is gone.</summary>
    public static async Task<TValue?> InvokeSafeAsync<TValue>(this IJSObjectReference module, string identifier, params object?[]? args)
    {
        try
        {
            return await module.InvokeAsync<TValue>(identifier, args);
        }
        catch (JSDisconnectedException)
        {
            return default;
        }
        catch (OperationCanceledException)
        {
            return default;
        }
    }
}
