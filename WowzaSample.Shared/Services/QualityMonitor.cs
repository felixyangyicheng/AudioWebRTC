using System.Text.Json;

namespace WowzaSample.Services;

/// <summary>
/// #26: the N6 quality loop extracted from CallSession — one bridge hop per
/// 5 s tick (C15), typed parsing (F-#stats), report callback, start/stop owned
/// here. The session just re-projects the snapshot into its observable state.
/// </summary>
internal sealed class QualityMonitor
{
    /// <summary>Typed bridge contract for the peerStats payload (JS↔C# wire shape).</summary>
    private static readonly JsonSerializerOptions StatsOpts = new(JsonSerializerDefaults.Web);

    private readonly IMediaBridge _media;
    private readonly Func<IReadOnlyList<string>> _partnerIds;
    private CancellationTokenSource? _cts;

    public QualityMonitor(IMediaBridge media, Func<IReadOnlyList<string>> partnerIds)
    {
        _media = media;
        _partnerIds = partnerIds;
    }

    /// <summary>Raised once per tick with the fresh per-leg rows + the mic meter.</summary>
    public event Action<IReadOnlyList<PeerQuality>, double>? Report;

    public bool IsRunning => _cts is not null;

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _ = RunAsync(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(ct))
            {
                var json = await _media.GetPeerStatsAllJsonAsync(
                    JsonSerializer.Serialize(_partnerIds()));
                var report = Parse(json);

                var list = new List<PeerQuality>();
                if (report is not null)
                {
                    foreach (var e in report.Entries)
                    {
                        list.Add(new PeerQuality(
                            e.PartnerId, e.RttMs, Math.Round(e.LossPct, 1), e.Kbps, e.JitterMs, e.Level));
                    }
                }

                Report?.Invoke(list, report?.MicLevel ?? 0);
            }
        }
        catch (OperationCanceledException)
        {
            // polling stopped with the call
        }
    }

    private static PeerStatsReport? Parse(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PeerStatsReport>(json, StatsOpts);
        }
        catch (JsonException)
        {
            return null; // malformed stats frame — skip this sample
        }
    }
}
