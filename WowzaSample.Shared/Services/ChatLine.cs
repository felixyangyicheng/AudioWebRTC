namespace WowzaSample.Services;

/// <summary>One line of in-call text chat (C1, carried over WebRTC DataChannels).</summary>
/// <param name="SenderConnectionId">Connection id of the sender.</param>
/// <param name="SenderName">Display name of the sender at receive time.</param>
/// <param name="Text">Message text (trimmed, max 400 chars).</param>
/// <param name="AtUtc">Wall-clock timestamp for the transcript.</param>
public sealed record ChatLine(string SenderConnectionId, string SenderName, string Text, DateTime AtUtc);
