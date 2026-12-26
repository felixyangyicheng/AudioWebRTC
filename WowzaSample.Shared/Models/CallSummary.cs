namespace WowzaSample.Models;

/// <summary>CDR: a completed call, summarized for the lobby panel.</summary>
public sealed record CallSummary(
    List<string> ParticipantNames,
    DateTime EndedUtc,
    double DurationSeconds,
    string EndReason);
