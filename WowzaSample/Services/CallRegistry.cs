using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Process-wide singleton holding all signaling-hub state: users, active calls
/// and pending call offers. Every mutation and every read happens under one
/// lock, so concurrent hub invocations can never corrupt the collections,
/// observe torn state, or enumerate a list that another request mutates
/// (e.g. during SignalR payload serialization).
///
/// Compound operations that must be atomic (busy-check + call creation,
/// leave-call + call teardown) are exposed as single registry methods instead
/// of read-then-write sequences at the call site.
/// </summary>
public sealed class CallRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, User> _users = new();   // key: ConnectionId
    private readonly List<UserCall> _calls = [];
    private readonly List<CallOffer> _offers = [];

    public void AddUser(User user)
    {
        lock (_gate)
        {
            _users[user.ConnectionId] = user;
        }
    }

    public void RemoveUser(string connectionId)
    {
        lock (_gate)
        {
            _users.Remove(connectionId);
        }
    }

    public User? FindUser(string connectionId)
    {
        lock (_gate)
        {
            return _users.TryGetValue(connectionId, out var user) ? user : null;
        }
    }

    /// <summary>
    /// Recomputes <see cref="User.InCall"/> for every user and returns a fresh
    /// snapshot list safe to hand to SignalR for serialization.
    /// </summary>
    public List<User> GetUserListSnapshot()
    {
        lock (_gate)
        {
            var callMembers = new HashSet<string>(
                _calls.SelectMany(c => c.Users).Select(u => u.ConnectionId));

            var list = new List<User>(_users.Count);
            foreach (var user in _users.Values)
            {
                user.InCall = callMembers.Contains(user.ConnectionId);
                list.Add(user);
            }
            return list;
        }
    }

    public bool IsInCall(string connectionId)
    {
        lock (_gate)
        {
            return _calls.Any(c => c.Users.Any(u => u.ConnectionId == connectionId));
        }
    }

    public bool AreInSameCall(string connectionIdA, string connectionIdB)
    {
        lock (_gate)
        {
            return _calls.Any(c =>
                c.Users.Any(u => u.ConnectionId == connectionIdA) &&
                c.Users.Any(u => u.ConnectionId == connectionIdB));
        }
    }

    public void AddOffer(User caller, User callee)
    {
        lock (_gate)
        {
            _offers.Add(new CallOffer { Caller = caller, Callee = callee });
        }
    }

    /// <summary>Removes offers going from <paramref name="callerId"/> to <paramref name="calleeId"/>. Returns the number removed.</summary>
    public int RemoveOffer(string callerId, string calleeId)
    {
        lock (_gate)
        {
            return _offers.RemoveAll(o =>
                o.Caller.ConnectionId == callerId && o.Callee.ConnectionId == calleeId);
        }
    }

    public void RemoveOffersByCaller(string callerId)
    {
        lock (_gate)
        {
            _offers.RemoveAll(o => o.Caller.ConnectionId == callerId);
        }
    }

    /// <summary>
    /// Atomically checks that neither user is already in a call and, if so,
    /// creates the call. Returns false when either party is busy.
    /// </summary>
    public bool TryStartCall(User userA, User userB)
    {
        lock (_gate)
        {
            var ids = new HashSet<string> { userA.ConnectionId, userB.ConnectionId };
            if (_calls.Any(c => c.Users.Any(u => ids.Contains(u.ConnectionId))))
            {
                return false;
            }

            _calls.Add(new UserCall { Users = [userA, userB] });
            return true;
        }
    }

    /// <summary>
    /// Removes the user from their active call and returns the peers that remain
    /// in it. The call itself is dropped when fewer than two users are left.
    /// Returns an empty list when the user is not in a call.
    /// </summary>
    public List<User> LeaveCall(string connectionId)
    {
        lock (_gate)
        {
            var call = _calls.FirstOrDefault(c =>
                c.Users.Any(u => u.ConnectionId == connectionId));
            if (call is null)
            {
                return [];
            }

            call.Users.RemoveAll(u => u.ConnectionId == connectionId);
            var peers = call.Users.ToList();
            if (call.Users.Count < 2)
            {
                _calls.Remove(call);
            }
            return peers;
        }
    }

    // ── Inspection helpers (tests / diagnostics) ──

    public List<User> SnapshotUsers()
    {
        lock (_gate)
        {
            return _users.Values.ToList();
        }
    }

    public List<UserCall> SnapshotCalls()
    {
        lock (_gate)
        {
            return _calls.ToList();
        }
    }

    public List<CallOffer> SnapshotOffers()
    {
        lock (_gate)
        {
            return _offers.ToList();
        }
    }
}
