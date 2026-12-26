namespace WowzaSample.Services;

/// <summary>N6: live quality metrics for one mesh leg, sampled from getStats.</summary>
/// <param name="PartnerId">Connection id of the partner on this leg.</param>
/// <param name="RttMs">Round-trip time in ms (null until measured).</param>
/// <param name="LossPct">Inbound audio packet loss percentage.</param>
/// <param name="Kbps">Inbound audio bitrate.</param>
public sealed record PeerQuality(string PartnerId, int? RttMs, double LossPct, int Kbps);
