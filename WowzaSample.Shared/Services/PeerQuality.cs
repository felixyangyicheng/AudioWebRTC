namespace WowzaSample.Services;

/// <summary>N6: live quality metrics for one mesh leg, sampled from getStats.</summary>
/// <param name="PartnerId">Connection id of the partner on this leg.</param>
/// <param name="RttMs">Round-trip time in ms (null until measured).</param>
/// <param name="LossPct">Inbound audio packet loss percentage (over the sample interval).</param>
/// <param name="Kbps">Inbound audio bitrate.</param>
/// <param name="JitterMs">Inbound jitter buffer delay in ms.</param>
/// <param name="Level">Inbound audio level 0..1 (#11 meter).</param>
public sealed record PeerQuality(string PartnerId, int? RttMs, double LossPct, int Kbps, int JitterMs, double Level);

/// <summary>Wire shape of the bridge's peerStats() payload (typed instead of
/// hand-rolled JsonDocument poking — the field names ARE the JS↔C# contract).</summary>
public sealed record PeerStatsWire(string PartnerId, int? RttMs, double LossPct, int Kbps, int JitterMs, double Level);

/// <summary>#11: the whole poll response — per-leg entries + the local mic level.</summary>
public sealed record PeerStatsReport(List<PeerStatsWire> Entries, double MicLevel);
