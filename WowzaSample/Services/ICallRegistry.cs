using WowzaSample.Models;

namespace WowzaSample.Services;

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
    ValueTask AddUserAsync(User user);

    ValueTask RemoveUserAsync(string connectionId);

    ValueTask<User?> FindUserAsync(string connectionId);

    /// <summary>Recomputes InCall flags and returns a snapshot safe to broadcast.</summary>
    ValueTask<List<User>> GetUserListSnapshotAsync();

    ValueTask<bool> IsInCallAsync(string connectionId);

    ValueTask<bool> AreInSameCallAsync(string connectionIdA, string connectionIdB);

    ValueTask AddOfferAsync(User caller, User callee);

    ValueTask<int> RemoveOfferAsync(string callerId, string calleeId);

    ValueTask<int> RemoveOffersByCallerAsync(string callerId);

    /// <summary>Atomic busy-check + call creation; false when either party is busy.</summary>
    ValueTask<bool> TryStartCallAsync(User userA, User userB);

    /// <summary>Atomically removes the user from their call; returns remaining peers.</summary>
    ValueTask<List<User>> LeaveCallAsync(string connectionId);

    // Inspection helpers (tests / diagnostics).
    ValueTask<List<User>> SnapshotUsersAsync();

    ValueTask<List<UserCall>> SnapshotCallsAsync();

    ValueTask<List<CallOffer>> SnapshotOffersAsync();
}
