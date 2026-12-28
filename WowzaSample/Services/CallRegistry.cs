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
///
/// Perf (P5): a per-connection index (_callIndex) makes busy-checks, call
/// lookup and teardown O(1); only the offer list is scanned linearly (it is
/// bounded by pending invitations and tiny in practice).
/// </summary>
internal sealed class CallRegistry : ICallRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, User> _users = new();   // key: ConnectionId
    private readonly List<UserCall> _calls = [];
    private readonly List<CallOffer> _offers = [];
    private readonly Dictionary<string, UserCall> _callIndex = new(); // key: member ConnectionId

    // S3: 0 = unlimited. Guards demo deployments against unbounded growth.
    private readonly int _maxUsers;
    private readonly int _maxOffersPerCaller;
    // B8: cap on DISTINCT rooms (groups/index entries a client could mint).
    private readonly int _maxRooms;
    // E25: cap on members of ONE call — a mesh costs O(n) legs per participant
    // (N² total connections + uplink); without a bound one lobby could wedge
    // every browser in it. 0 = unlimited.
    private readonly int _maxCallParticipants;

    public CallRegistry(int maxUsers = 0, int maxPendingOffersPerCaller = 0, int maxRooms = 0,
        int maxCallParticipants = 0)
    {
        _maxUsers = maxUsers;
        _maxOffersPerCaller = maxPendingOffersPerCaller;
        _maxRooms = maxRooms;
        _maxCallParticipants = maxCallParticipants;
    }

    public void AddUser(User user) => TryAddUser(user);

    public bool TryAddUser(User user)
    {
        lock (_gate)
        {
            if (_maxUsers > 0 && !_users.ContainsKey(user.ConnectionId) && _users.Count >= _maxUsers)
            {
                return false;
            }

            if (_maxRooms > 0 &&
                !_users.ContainsKey(user.ConnectionId) &&
                !_users.Values.Any(u => u.Room == user.Room) &&
                _users.Values.Select(u => u.Room).Distinct().Count() >= _maxRooms)
            {
                return false; // B8: brand-new room but the room budget is spent
            }

            _users[user.ConnectionId] = user;
            return true;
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
    public List<User> GetUserListSnapshot(string? room = null)
    {
        lock (_gate)
        {
            var list = new List<User>(_users.Count);
            foreach (var user in _users.Values)
            {
                if (room is not null && user.Room != room)
                {
                    continue;
                }

                user.InCall = _callIndex.ContainsKey(user.ConnectionId);
                list.Add(user);
            }
            return list;
        }
    }

    public bool IsInCall(string connectionId)
    {
        lock (_gate)
        {
            return _callIndex.ContainsKey(connectionId);
        }
    }

    public bool AreInSameCall(string connectionIdA, string connectionIdB)
    {
        lock (_gate)
        {
            return _callIndex.TryGetValue(connectionIdA, out var callA)
                && _callIndex.TryGetValue(connectionIdB, out var callB)
                && ReferenceEquals(callA, callB);
        }
    }

    /// <summary>Round-3 #1: one lock pass validates presence + same-call and
    /// hands out a wire copy (TTL touch is a no-op in-process).</summary>
    public User? RelayCheck(string senderId, string targetId)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(senderId, out var sender) || !_users.ContainsKey(targetId))
            {
                return null;
            }

            if (!_callIndex.TryGetValue(senderId, out var callA)
                || !_callIndex.TryGetValue(targetId, out var callB)
                || !ReferenceEquals(callA, callB))
            {
                return null;
            }

            return sender.ToWire();
        }
    }

    public void AddOffer(User caller, User callee) => TryAddOffer(caller, callee);

    public bool TryAddOffer(User caller, User callee)
    {
        lock (_gate)
        {
            // One pending offer per caller->callee pair (matches the Redis
            // implementation's HSETNX semantics, P15).
            if (_offers.Exists(o =>
                    o.Caller.ConnectionId == caller.ConnectionId &&
                    o.Callee.ConnectionId == callee.ConnectionId))
            {
                return true;
            }

            if (_maxOffersPerCaller > 0 &&
                _offers.Count(o => o.Caller.ConnectionId == caller.ConnectionId) >= _maxOffersPerCaller)
            {
                return false;
            }

            _offers.Add(new CallOffer { Caller = caller, Callee = callee });
            return true;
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

    public int RemoveOffersByCaller(string callerId)
    {
        lock (_gate)
        {
            return _offers.RemoveAll(o => o.Caller.ConnectionId == callerId);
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
            if (_callIndex.ContainsKey(userA.ConnectionId) || _callIndex.ContainsKey(userB.ConnectionId))
            {
                return false;
            }

            var call = new UserCall { Users = [userA, userB] };
            _calls.Add(call);
            _callIndex[userA.ConnectionId] = call;
            _callIndex[userB.ConnectionId] = call;
            return true;
        }
    }

    /// <summary>M1 (mesh): atomically add a free user to an existing call.</summary>
    public List<User>? JoinCall(User joiner, string existingMemberId)
    {
        lock (_gate)
        {
            if (!_callIndex.TryGetValue(existingMemberId, out var call))
            {
                return null;
            }

            if (!_callIndex.ContainsKey(joiner.ConnectionId))
            {
                if (_maxCallParticipants > 0 && call.Users.Count >= _maxCallParticipants)
                {
                    return null; // E25: conference is full
                }

                call.Users.Add(joiner);
                _callIndex[joiner.ConnectionId] = call;
            }
            else if (call.Users.Exists(u => u.ConnectionId == joiner.ConnectionId))
            {
                // already a member (idempotent re-join)
            }
            else
            {
                // joiner busy in a DIFFERENT call — cannot merge
                return null;
            }

            return call.Users.Where(u => u.ConnectionId != joiner.ConnectionId).ToList();
        }
    }

    /// <summary>
    /// Removes the user from their active call and returns the peers that remain
    /// in it. The call itself is dropped when fewer than two users are left.
    /// Returns an empty list when the user is not in a call.
    /// </summary>
    public LeaveOutcome LeaveCall(string connectionId)
    {
        lock (_gate)
        {
            if (!_callIndex.TryGetValue(connectionId, out var call))
            {
                return new LeaveOutcome([], null, false);
            }

            var startedUtc = call.StartedUtc;
            _callIndex.Remove(connectionId);
            call.Users.RemoveAll(u => u.ConnectionId == connectionId);
            var peers = call.Users.ToList();
            var destroyed = false;
            if (call.Users.Count < 2)
            {
                _calls.Remove(call);
                destroyed = true;
                foreach (var peer in peers)
                {
                    _callIndex.Remove(peer.ConnectionId);
                }
            }
            return new LeaveOutcome(peers, startedUtc, destroyed);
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

    // ── ICallRegistry async surface (perf/scale P15) ──────────────────────
    // The in-process implementation is fully synchronous; these explicit
    // implementations exist so hub/broadcaster can program against the async
    // distributed contract (RedisCallRegistry) without two code paths.

    ValueTask<bool> ICallRegistry.TryAddUserAsync(User user) => new(TryAddUser(user));
    ValueTask ICallRegistry.RemoveUserAsync(string connectionId) { RemoveUser(connectionId); return default; }
    ValueTask<User?> ICallRegistry.FindUserAsync(string connectionId) => new ValueTask<User?>(FindUser(connectionId));
    ValueTask<List<User>> ICallRegistry.GetUserListSnapshotAsync(string? room) => new(GetUserListSnapshot(room));
    ValueTask<bool> ICallRegistry.IsInCallAsync(string connectionId) => new(IsInCall(connectionId));
    ValueTask<bool> ICallRegistry.AreInSameCallAsync(string connectionIdA, string connectionIdB) => new(AreInSameCall(connectionIdA, connectionIdB));
    ValueTask<User?> ICallRegistry.RelayCheckAsync(string senderConnectionId, string targetConnectionId) => new(RelayCheck(senderConnectionId, targetConnectionId));
    ValueTask<bool> ICallRegistry.TryAddOfferAsync(User caller, User callee) => new(TryAddOffer(caller, callee));
    ValueTask<int> ICallRegistry.RemoveOfferAsync(string callerId, string calleeId) => new(RemoveOffer(callerId, calleeId));
    ValueTask<int> ICallRegistry.RemoveOffersByCallerAsync(string callerId) => new(RemoveOffersByCaller(callerId));
    ValueTask<bool> ICallRegistry.TryStartCallAsync(User userA, User userB) => new(TryStartCall(userA, userB));
    ValueTask<List<User>?> ICallRegistry.JoinCallAsync(User joiner, string existingMemberId) => new(JoinCall(joiner, existingMemberId));
    ValueTask<LeaveOutcome> ICallRegistry.LeaveCallAsync(string connectionId) => new(LeaveCall(connectionId));
    ValueTask ICallRegistry.TouchAsync(string connectionId) => default; // no TTL in-process (C1)
    ValueTask<List<User>> ICallRegistry.SnapshotUsersAsync() => new(SnapshotUsers());
    ValueTask<List<UserCall>> ICallRegistry.SnapshotCallsAsync() => new(SnapshotCalls());
    ValueTask<List<CallOffer>> ICallRegistry.SnapshotOffersAsync() => new(SnapshotOffers());
}
