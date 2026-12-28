using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>Result of leaving a call: who remains, when the call started, and
/// whether this departure destroyed it (CDR hook).</summary>
public sealed record LeaveOutcome(List<User> Peers, DateTime? StartedUtc, bool CallDestroyed);

/// <summary>
/// Storage surface for hub state (users / calls / offers).
/// <para>
/// Async first-class so implementations can be distributed. The in-process
/// <see cref="CallRegistry"/> satisfies it with synchronous work; the Redis
/// implementation (perf/scale P15) executes each compound operation as a
/// single atomic Lua script, so busy-check + call creation, offer consumption
/// and call teardown remain race-free ACROSS app instances, not just within
/// one process.
/// </para>
/// </summary>
public interface ICallRegistry
{
    /// <summary>Adds a user unless the lobby cap (S3) is reached; false when rejected.</summary>
    ValueTask<bool> TryAddUserAsync(User user);

    ValueTask RemoveUserAsync(string connectionId);

    ValueTask<User?> FindUserAsync(string connectionId);

    /// <summary>Recomputes InCall flags and returns a snapshot safe to broadcast.</summary>
    /// <summary>N9: optionally filter to one room (null = all rooms).</summary>
    ValueTask<List<User>> GetUserListSnapshotAsync(string? room = null);

    ValueTask<bool> IsInCallAsync(string connectionId);

    ValueTask<bool> AreInSameCallAsync(string connectionIdA, string connectionIdB);

    /// <summary>Adds a pending offer unless the caller already has too many (S3); false when rejected.</summary>
    ValueTask<bool> TryAddOfferAsync(User caller, User callee);

    ValueTask<int> RemoveOfferAsync(string callerId, string calleeId);

    ValueTask<int> RemoveOffersByCallerAsync(string callerId);

    /// <summary>Atomic busy-check + call creation; false when either party is busy.</summary>
    ValueTask<bool> TryStartCallAsync(User userA, User userB);

    /// <summary>
    /// M1 (mesh): atomically adds <paramref name="joiner"/> to the existing call of
    /// <paramref name="existingMemberId"/>. Returns the OTHER members (excluding the
    /// joiner), or null when that member is not in a call. Idempotent: a joiner who
    /// is already a member gets the same list without duplicating. Null also when the
    /// call is FULL (E25: implementation-side MaxCallParticipants budget).
    /// </summary>
    ValueTask<List<User>?> JoinCallAsync(User joiner, string existingMemberId);

    /// <summary>Atomically removes the user from their call; peers + teardown info.</summary>
    ValueTask<LeaveOutcome> LeaveCallAsync(string connectionId);

    /// <summary>C1 heartbeat for distributed stores: refreshes the presence,
    /// call and outgoing-offer TTLs owned by this connection. No-op in the
    /// in-process registry.</summary>
    ValueTask TouchAsync(string connectionId);

    /// <summary>Round-3 (#1/#2): one-shot validation for SendSignal relays —
    /// both connections must be live and share an ACTIVE call. Distributed
    /// stores additionally renew their TTLs here, but at most once per 30 s
    /// (a trickle-candidate storm must not pay a full touch round every time).
    /// Returns a WIRE COPY of the sender, or null when the frame must be dropped.</summary>
    ValueTask<User?> RelayCheckAsync(string senderConnectionId, string targetConnectionId);

    // Inspection helpers (tests / diagnostics).
    ValueTask<List<User>> SnapshotUsersAsync();

    ValueTask<List<UserCall>> SnapshotCallsAsync();

    ValueTask<List<CallOffer>> SnapshotOffersAsync();
}
