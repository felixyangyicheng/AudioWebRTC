namespace WowzaSample.Services;

/// <summary>
/// #26: one-shot cancellable delay with an async continuation — the shape both
/// call timeouts (R3 outgoing ring, A2 incoming auto-decline) needed; owns its
/// CancellationTokenSource so restart/cancel/dispose can never leak one.
/// </summary>
internal sealed class TimeoutGuard
{
    private CancellationTokenSource? _cts;

    public bool IsArmed => _cts is not null;

    /// <summary>Cancels any pending alarm and arms a new one.</summary>
    public void Restart(TimeSpan delay, Func<Task> onElapsed)
    {
        Cancel();
        _cts = new CancellationTokenSource();
        _ = RunAsync(_cts.Token, delay, onElapsed);
    }

    public void Cancel()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private static async Task RunAsync(CancellationToken ct, TimeSpan delay, Func<Task> onElapsed)
    {
        try
        {
            await Task.Delay(delay, ct);
            await onElapsed();
        }
        catch (OperationCanceledException)
        {
            // answered / declined / replaced in time
        }
    }
}
