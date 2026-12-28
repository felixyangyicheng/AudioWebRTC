using System.Text.Json;
using System.Collections.Concurrent;
using StackExchange.Redis;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Distributed <see cref="ICallRegistry"/> backed by Redis (P15 + C1 + T3).
///
/// <para>
/// Every compound operation runs as ONE atomic Lua script (P15); every entity
/// key carries a TTL refreshed by the browser's <c>hub.Touch</c> heartbeat so
/// crashed instances' state self-heals (C1). Index SETs (no KEYS command
/// anywhere, T3) drive enumeration, and every index read prunes entries whose
/// entity key has expired, keeping the indexes consistent with the TTL'd data.
/// </para>
///
/// Storage layout (inside the configured key prefix):
/// <code>
/// u:{connId}             JSON(User)         TTL presence   — presence record
/// c:{connId}             JSON({users:[…]})  TTL presence   — one per member
/// o:{caller}|{callee}    JSON(CallOffer)    TTL presence   — pending offer
/// idx:users              SET connIds                        — enumeration index
/// idx:calls              SET connIds                        — members in a call
/// idx:offers             SET pair fields                    — enumeration index
/// ofr:{callerId}         SET calleeIds                      — caller fan-out + cap
/// idx:rooms              SET room names                     — B8 room budget (self-pruned)
/// </code>
/// </summary>
internal sealed class RedisCallRegistry : ICallRegistry, IDisposable, IAsyncDisposable
{
    // Leave a call: prune member keys/index; return {peers, started, destroyed} (CDR).
    // KEYS: c:{me}, idx:calls ; ARGV: ttl, meId, callPrefix
    private const string LeaveCallLua = """
        local v = redis.call('GET', KEYS[1])
        if not v then return cjson.encode({ peers = {}, destroyed = false }) end
        redis.call('DEL', KEYS[1])
        redis.call('SREM', KEYS[2], ARGV[2])
        local call = cjson.decode(v)
        local peers = {}
        for _, u in ipairs(call.users) do
            if u.ConnectionId ~= ARGV[2] then
                redis.call('DEL', ARGV[3] .. u.ConnectionId)
                redis.call('SREM', KEYS[2], u.ConnectionId)
                table.insert(peers, u)
            end
        end
        local destroyed = (#peers < 2)
        if not destroyed then
            local nc = cjson.encode({ users = peers, started = call.started })
            for _, u in ipairs(peers) do
                redis.call('SET', ARGV[3] .. u.ConnectionId, nc, 'EX', ARGV[1])
                redis.call('SADD', KEYS[2], u.ConnectionId)
            end
        end
        return cjson.encode({ peers = peers, started = call.started, destroyed = destroyed })
        """;

    // KEYS: c:{a}, c:{b}, idx:calls ; ARGV: ttl, a, b, userAJson, userBJson, startedIso
    private const string TryStartCallLua = """
        if redis.call('EXISTS', KEYS[1]) == 1 or redis.call('EXISTS', KEYS[2]) == 1 then
            return 0
        end
        local call = cjson.encode({ users = { cjson.decode(ARGV[4]), cjson.decode(ARGV[5]) }, started = ARGV[6] })
        redis.call('SET', KEYS[1], call, 'EX', ARGV[1])
        redis.call('SET', KEYS[2], call, 'EX', ARGV[1])
        redis.call('SADD', KEYS[3], ARGV[2], ARGV[3])
        return 1
        """;

    // Offer TTL refresh fan-out for one caller (second script of TouchAsync).
    // KEYS: ofr:{caller} ; ARGV: ttl, caller, offerPrefix
    private const string TouchOffersLua = """
        for _, cb in ipairs(redis.call('SMEMBERS', KEYS[1])) do
            redis.call('EXPIRE', ARGV[3] .. ARGV[2] .. '|' .. cb, ARGV[1])
        end
        return 1
        """;

    // Add offer unless the caller is at the pending cap; live-count is
    // self-healing (live-check uses the real offer prefix from ARGV[6]).
    // (declared after the presence/room scripts below — see the region.)
    //
    // C17: the formerly inline scripts, hoisted next to the rest so ALL Lua
    // in this type lives in one greppable block.

    // Add/refresh a presence record; enforces MaxUsers + the B8 room budget.
    // KEYS: u:{conn}, idx:users, idx:rooms ; ARGV: connId, userJson, ttl,
    // maxUsers, prefix, room, maxRooms
    private const string TryAddUserLua = """
        local existing = redis.call('GET', KEYS[1])
        if existing then
            redis.call('SET', KEYS[1], ARGV[2], 'EX', ARGV[3])
            redis.call('SADD', KEYS[2], ARGV[1])
            return 1
        end
        local max = tonumber(ARGV[4])
        if max > 0 then
            local live = 0
            for _, m in ipairs(redis.call('SMEMBERS', KEYS[2])) do
                if redis.call('EXISTS', ARGV[5] .. 'u:' .. m) == 1 then
                    live = live + 1
                else
                    redis.call('SREM', KEYS[2], m)
                end
            end
        if live >= max then return 0 end
        end
        -- B8: a BRAND-NEW room needs budget; existing rooms always admit.
        local maxr = tonumber(ARGV[7])
        if maxr > 0 and redis.call('SISMEMBER', KEYS[3], ARGV[6]) == 0
            and redis.call('SCARD', KEYS[3]) >= maxr then
            return 0
        end
        redis.call('SET', KEYS[1], ARGV[2], 'EX', ARGV[3])
        redis.call('SADD', KEYS[2], ARGV[1])
        redis.call('SADD', KEYS[3], ARGV[6])
        return 1
        """;

    // Drop presence; returns the departed user's room ("" = unknown).
    // KEYS: u:{conn}, idx:users ; ARGV: connId
    private const string RemoveUserLua = """
        local uj = redis.call('GET', KEYS[1])
        redis.call('DEL', KEYS[1])
        redis.call('SREM', KEYS[2], ARGV[1])
        if uj then
            local ok, u = pcall(cjson.decode, uj)
            if ok and u.Room then return u.Room end
        end
        return ''
        """;

    // B8: reclaim a room from idx:rooms once no live user remains in it.
    // KEYS: idx:users, idx:rooms ; ARGV: room, userPrefix
    private const string ReclaimRoomLua = """
        for _, m in ipairs(redis.call('SMEMBERS', KEYS[1])) do
            local s = redis.call('GET', ARGV[2] .. 'u:' .. m)
            if s then
                local ok, u = pcall(cjson.decode, s)
                if ok and u.Room == ARGV[1] then return 0 end
            end
        end
        redis.call('SREM', KEYS[2], ARGV[1])
        return 1
        """;

    // C1 heartbeat: refresh own presence + whole-call member TTLs.
    // KEYS: u:{conn}, c:{conn} ; ARGV: ttl, callPrefix, userPrefix
    private const string TouchPresenceLua = """
        if redis.call('EXISTS', KEYS[1]) == 1 then
            redis.call('EXPIRE', KEYS[1], ARGV[1])
        end
        local v = redis.call('GET', KEYS[2])
        if v then
            local call = cjson.decode(v)
            for _, u in ipairs(call.users) do
                redis.call('EXPIRE', ARGV[2] .. u.ConnectionId, ARGV[1])
                redis.call('EXPIRE', ARGV[3] .. u.ConnectionId, ARGV[1])
            end
        end
        return 1
        """;

    // KEYS: o:pair, ofr:{caller}, idx:callers, idx:offers
    // ARGV: caller, callee, json, ttl, max, offerPrefix
    private const string TryAddOfferLua = """
        if redis.call('EXISTS', KEYS[1]) == 1 then
            return 1
        end
        local max = tonumber(ARGV[5])
        if max > 0 then
            local live = 0
            for _, cb in ipairs(redis.call('SMEMBERS', KEYS[2])) do
                if redis.call('EXISTS', ARGV[6] .. ARGV[1] .. '|' .. cb) == 1 then
                    live = live + 1
                else
                    redis.call('SREM', KEYS[2], cb)
                end
            end
            if live >= max then return 0 end
        end
        redis.call('SET', KEYS[1], ARGV[3], 'EX', ARGV[4])
        redis.call('SADD', KEYS[2], ARGV[2])
        redis.call('SADD', KEYS[3], ARGV[1])
        redis.call('SADD', KEYS[4], ARGV[1] .. '|' .. ARGV[2])
        return 1
        """;

    // KEYS: o:pair, ofr:{caller}, idx:callers, idx:offers ; ARGV: caller, callee
    private const string RemoveOfferLua = """
        local existed = redis.call('DEL', KEYS[1])
        redis.call('SREM', KEYS[2], ARGV[2])
        redis.call('SREM', KEYS[4], ARGV[1] .. '|' .. ARGV[2])
        if redis.call('SCARD', KEYS[2]) == 0 then
            redis.call('DEL', KEYS[2])
            redis.call('SREM', KEYS[3], ARGV[1])
        end
        return existed
        """;

    // KEYS: ofr:{caller}, idx:callers, idx:offers ; ARGV: caller, offerPrefix
    private const string RemoveOffersByCallerLua = """
        local removed = 0
        for _, cb in ipairs(redis.call('SMEMBERS', KEYS[1])) do
            redis.call('DEL', ARGV[2] .. ARGV[1] .. '|' .. cb)
            redis.call('SREM', KEYS[3], ARGV[1] .. '|' .. cb)
            removed = removed + 1
        end
        redis.call('DEL', KEYS[1])
        redis.call('SREM', KEYS[2], ARGV[1])
        return removed
        """;

    // KEYS: idx:users, idx:rooms ; ARGV: userPrefix, callPrefix, room ("" = all, N9)
    // B8: also self-heals idx:rooms (crashed instances left rooms behind).
    private const string SnapshotUsersLua = """
        local out = {}
        local seenRooms = {}
        for _, m in ipairs(redis.call('SMEMBERS', KEYS[1])) do
            local s = redis.call('GET', ARGV[1] .. m)
            if s then
                local u = cjson.decode(s)
                if u.Room then seenRooms[u.Room] = true end
                if ARGV[3] == '' or u.Room == ARGV[3] then
                    u.InCall = (redis.call('EXISTS', ARGV[2] .. m) == 1)
                    table.insert(out, cjson.encode(u))
                end
            else
                redis.call('SREM', KEYS[1], m)
            end
        end
        for _, rm in ipairs(redis.call('SMEMBERS', KEYS[2])) do
            if not seenRooms[rm] then redis.call('SREM', KEYS[2], rm) end
        end
        return out
        """;

    // KEYS: idx:calls ; ARGV: callPrefix
    private const string SnapshotCallsLua = """
        local seen = {}
        local out = {}
        for _, m in ipairs(redis.call('SMEMBERS', KEYS[1])) do
            local v = redis.call('GET', ARGV[1] .. m)
            if v then
                if not seen[v] then seen[v] = true; table.insert(out, v) end
            else
                redis.call('SREM', KEYS[1], m)
            end
        end
        return out
        """;

    // KEYS: idx:offers ; ARGV: offerPrefix
    private const string SnapshotOffersLua = """
        local out = {}
        for _, pair in ipairs(redis.call('SMEMBERS', KEYS[1])) do
            local v = redis.call('GET', ARGV[1] .. pair)
            if v then
                table.insert(out, v)
            else
                redis.call('SREM', KEYS[1], pair)
            end
        end
        return out
        """;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IConnectionMultiplexer _mux;
    private readonly bool _ownsMultiplexer;
    private readonly IDatabase _db;
    private readonly string _p;            // key prefix
    private readonly RedisKey _idxUsers, _idxCalls, _idxCallers, _idxOffers;
    private readonly RedisKey _idxRooms; // B8: distinct-room budget (self-pruned)
    private readonly int _maxUsers;
    private readonly int _maxOffersPerCaller;
    private readonly int _maxRooms; // B8; 0 = unlimited
    private readonly int _maxCallParticipants; // E25; 0 = unlimited
    private readonly TimeSpan _presenceTtl;

    /// <summary>Normalized connection string: tolerate Redis being down at
    /// startup — connect lazily and let the ResilientCallRegistry decorator
    /// handle runtime failures gracefully (T).</summary>
    private static ConnectionMultiplexer ConnectLazily(string connectionString)
    {
        var cs = connectionString.Contains("abortConnect", StringComparison.OrdinalIgnoreCase)
            ? connectionString
            : connectionString.TrimEnd(',') + ",abortConnect=false";
        return ConnectionMultiplexer.Connect(cs);
    }

    /// <summary>Standalone / test use: owns (and disposes) its connection.</summary>
    public RedisCallRegistry(
        string connectionString,
        string keyPrefix = "{webrtc}",
        int maxUsers = 0,
        int maxPendingOffersPerCaller = 0,
        int maxRooms = 0,
        int maxCallParticipants = 0,
        TimeSpan? presenceTtl = null)
        : this(ConnectLazily(connectionString), ownsMultiplexer: true,
            keyPrefix, maxUsers, maxPendingOffersPerCaller, maxRooms, maxCallParticipants, presenceTtl)
    {
    }

    /// <summary>Shared-multiplexer use (DI): the connection is disposed by its
    /// owner, NOT by this registry.</summary>
    public RedisCallRegistry(
        IConnectionMultiplexer multiplexer,
        // N3: the hash tag keeps every related key on ONE cluster slot, so the
        // multi-key Lua scripts remain CROSSSLOT-safe on Redis Cluster.
        string keyPrefix = "{webrtc}",
        int maxUsers = 0,
        int maxPendingOffersPerCaller = 0,
        int maxRooms = 0,
        int maxCallParticipants = 0,
        TimeSpan? presenceTtl = null)
        : this(multiplexer, ownsMultiplexer: false, keyPrefix, maxUsers,
            maxPendingOffersPerCaller, maxRooms, maxCallParticipants, presenceTtl)
    {
    }

    private RedisCallRegistry(
        IConnectionMultiplexer multiplexer,
        bool ownsMultiplexer,
        string keyPrefix,
        int maxUsers,
        int maxPendingOffersPerCaller,
        int maxRooms,
        int maxCallParticipants,
        TimeSpan? presenceTtl)
    {
        _mux = multiplexer;
        _ownsMultiplexer = ownsMultiplexer;
        _db = multiplexer.GetDatabase();
        _p = keyPrefix;
        _idxUsers = keyPrefix + "idx:users";
        _idxCalls = keyPrefix + "idx:calls";
        _idxCallers = keyPrefix + "idx:callers";
        _idxOffers = keyPrefix + "idx:offers";
        _idxRooms = keyPrefix + "idx:rooms";
        _maxUsers = maxUsers;
        _maxOffersPerCaller = maxPendingOffersPerCaller;
        _maxRooms = maxRooms;
        _maxCallParticipants = maxCallParticipants;
        _presenceTtl = presenceTtl ?? TimeSpan.FromSeconds(120);
    }

    private RedisKey UserKey(string id) => _p + "u:" + id;
    private RedisKey CallKey(string id) => _p + "c:" + id;
    private RedisKey OfferKey(string caller, string callee) => _p + "o:" + caller + "|" + callee;
    private RedisKey OfrKey(string caller) => _p + "ofr:" + caller;

    public async ValueTask<bool> TryAddUserAsync(User user)
    {
        // The user-presence count loop needs the bare "u:" space; we keep the
        // prefix scheme opaque to Lua by passing fully-qualified keys and,
        // where a loop is required, the prefix as ARGV.
        var result = await EvalAsync(
            TryAddUserLua,
            [UserKey(user.ConnectionId), _idxUsers, _idxRooms],
            [user.ConnectionId, Serialize(user), (int)_presenceTtl.TotalSeconds, _maxUsers, _p,
                user.Room, _maxRooms]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask RemoveUserAsync(string connectionId)
    {
        // Drop presence (indexed) and leave any active call atomically enough
        // for a demo: the leave script prunes call index/keys.
        // B8: also reports the departed room, then reclaims it from idx:rooms
        // when no live user remains in it.
        var departed = await EvalAsync(
            RemoveUserLua,
            [UserKey(connectionId), _idxUsers],
            [connectionId]).ConfigureAwait(false);

        var room = (string?)departed;
        if (!string.IsNullOrEmpty(room))
        {
            await EvalAsync(
                ReclaimRoomLua,
                [_idxUsers, _idxRooms],
                [room!, _p]).ConfigureAwait(false);
        }

        await EvalAsync(
            LeaveCallLua,
            [CallKey(connectionId), _idxCalls],
            [(int)_presenceTtl.TotalSeconds, connectionId, _p + "c:"]).ConfigureAwait(false);
    }

    public async ValueTask<User?> FindUserAsync(string connectionId)
    {
        var v = await _db.StringGetAsync(UserKey(connectionId)).ConfigureAwait(false);
        return v.IsNull ? null : Deserialize<User>(v);
    }

    public async ValueTask<List<User>> GetUserListSnapshotAsync(string? room = null)
    {
        var result = await EvalAsync(
            SnapshotUsersLua, [_idxUsers, _idxRooms], [_p + "u:", _p + "c:", room ?? ""]).ConfigureAwait(false);
        return ToUserList(result);
    }

    public async ValueTask<bool> IsInCallAsync(string connectionId)
        => await _db.SetContainsAsync(_idxCalls, connectionId).ConfigureAwait(false);

    public async ValueTask<bool> AreInSameCallAsync(string connectionIdA, string connectionIdB)
    {
        var values = await _db.StringGetAsync([CallKey(connectionIdA), CallKey(connectionIdB)]).ConfigureAwait(false);
        if (values[0].IsNull || values[1].IsNull)
        {
            return false;
        }

        var callA = Deserialize<CallDoc>(values[0]);
        return callA.Users.Exists(u => u.ConnectionId == connectionIdB);
    }

    // Round-3 #1/#2: SendSignal hot path — ONE script validates both presences,
    // same-call membership, and (every 30 s via the "touch:" NX key) renews
    // whole-call member TTLs + outgoing-offer TTLs. Previously a single relayed
    // ICE candidate cost 5-6 Redis round-trips (Touch x2 + Find x2 + AreInSameCall x2).
    // KEYS: u:{sender}, u:{target}, c:{sender}, touch:{sender}
    // ARGV: targetId, ttl, callPrefix, userPrefix, offerPrefix, senderId, ofrKey
    private const string RelayCheckLua = """
        local ua = redis.call('GET', KEYS[1])
        if not ua then return nil end
            if redis.call('EXISTS', KEYS[2]) == 0 then return nil end
            local ca = redis.call('GET', KEYS[3])
            if not ca then return nil end
            local call = cjson.decode(ca)
            local same = false
            for _, u in ipairs(call.users) do
                if u.ConnectionId == ARGV[1] then
                    same = true
                    break
                end
            end
            if not same then return nil end
        if redis.call('SET', KEYS[4], '1', 'EX', 30, 'NX') then
            for _, u in ipairs(call.users) do
                redis.call('EXPIRE', ARGV[3] .. u.ConnectionId, ARGV[2])
                redis.call('EXPIRE', ARGV[4] .. u.ConnectionId, ARGV[2])
            end
            for _, cb in ipairs(redis.call('SMEMBERS', ARGV[7])) do
                redis.call('EXPIRE', ARGV[5] .. ARGV[6] .. '|' .. cb, ARGV[2])
            end
        end
        return ua
        """;

    public async ValueTask<User?> RelayCheckAsync(string senderConnectionId, string targetConnectionId)
    {
        var result = await EvalAsync(
            RelayCheckLua,
            [UserKey(senderConnectionId), UserKey(targetConnectionId), CallKey(senderConnectionId),
                (RedisKey)(_p + "touch:" + senderConnectionId)],
            [targetConnectionId, (int)_presenceTtl.TotalSeconds, _p + "c:", _p + "u:", _p + "o:",
                senderConnectionId, _p + "ofr:" + senderConnectionId]).ConfigureAwait(false);

        if (result.IsNull)
        {
            return null;
        }

        // Copy on the way out — never hand the live wire object downstream.
        return Deserialize<User>((string)result!).ToWire();
    }

    public async ValueTask<bool> TryAddOfferAsync(User caller, User callee)
    {
        var result = await EvalAsync(
            TryAddOfferLua,
            [OfferKey(caller.ConnectionId, callee.ConnectionId), OfrKey(caller.ConnectionId), _idxCallers, _idxOffers],
            [
                caller.ConnectionId,
                callee.ConnectionId,
                Serialize(new CallOffer { Caller = caller, Callee = callee }),
                (int)_presenceTtl.TotalSeconds,
                _maxOffersPerCaller,
                _p + "o:",
            ]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask<int> RemoveOfferAsync(string callerId, string calleeId)
    {
        var result = await EvalAsync(
            RemoveOfferLua,
            [OfferKey(callerId, calleeId), OfrKey(callerId), _idxCallers, _idxOffers],
            [callerId, calleeId]).ConfigureAwait(false);
        return (int)(long)result;
    }

    public async ValueTask<int> RemoveOffersByCallerAsync(string callerId)
    {
        var result = await EvalAsync(
            RemoveOffersByCallerLua,
            [OfrKey(callerId), _idxCallers, _idxOffers],
            [callerId, _p + "o:"]).ConfigureAwait(false);
        return (int)(long)result;
    }

    public async ValueTask<bool> TryStartCallAsync(User userA, User userB)
    {
        var result = await EvalAsync(
            TryStartCallLua,
            [CallKey(userA.ConnectionId), CallKey(userB.ConnectionId), _idxCalls],
            [
                (int)_presenceTtl.TotalSeconds,
                userA.ConnectionId,
                userB.ConnectionId,
                Serialize(userA),
                Serialize(userB),
                DateTime.UtcNow.ToString("O"), // CDR start stamp (ISO-8601 UTC)
            ]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask<LeaveOutcome> LeaveCallAsync(string connectionId)
    {
        var result = await EvalAsync(
            LeaveCallLua,
            [CallKey(connectionId), _idxCalls],
            [(int)_presenceTtl.TotalSeconds, connectionId, _p + "c:"]).ConfigureAwait(false);

        var wire = JsonSerializer.Deserialize<LeaveWire>((string?)result ?? "{}", JsonOpts)!;
        DateTime? started = DateTimeOffset.TryParse(
                wire.Started, null,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.RoundtripKind,
                out var dto)
            ? dto.UtcDateTime
            : null;
        return new LeaveOutcome(wire.Peers ?? [], started, wire.Destroyed);
    }

    // M1 (mesh): join an existing member's call atomically.
    // KEYS: c:{existing}, idx:calls ; ARGV: ttl, joinerId, joinerJson, callPrefix, maxParticipants
    // Returns the encoded array of OTHER members, or "BUSY"/"NOCALL"/"FULL" (E25).
    private const string JoinCallLua = """
        local v = redis.call('GET', KEYS[1])
        if not v then return 'NOCALL' end
        if redis.call('EXISTS', ARGV[4] .. ARGV[2]) == 1 then return 'BUSY' end
        local call = cjson.decode(v)
        local maxp = tonumber(ARGV[5])
        if maxp > 0 and #call.users >= maxp then return 'FULL' end
        local others = {}
        local already = false
        for _, u in ipairs(call.users) do
            if u.ConnectionId == ARGV[2] then already = true end
            if u.ConnectionId ~= ARGV[2] then table.insert(others, u) end
        end
        if not already then
            table.insert(call.users, cjson.decode(ARGV[3]))
            local nc = cjson.encode(call)
            for _, u in ipairs(call.users) do
                redis.call('SET', ARGV[4] .. u.ConnectionId, nc, 'EX', ARGV[1])
                redis.call('SADD', KEYS[2], u.ConnectionId)
            end
        end
        return cjson.encode(others)
        """;

    public async ValueTask<List<User>?> JoinCallAsync(User joiner, string existingMemberId)
    {
        var result = await EvalAsync(
            JoinCallLua,
            [CallKey(existingMemberId), _idxCalls],
            [
                (int)_presenceTtl.TotalSeconds,
                joiner.ConnectionId,
                Serialize(joiner),
                _p + "c:",
                _maxCallParticipants,
            ]).ConfigureAwait(false);

        if (result.IsNull)
        {
            return null;
        }

        var raw = (string?)result;
        return raw is null or "NOCALL" or "BUSY" or "FULL"
            ? null
            : JsonSerializer.Deserialize<List<User>>(raw, JsonOpts);
    }

    /// <summary>C1 heartbeat: refresh presence + whole-call + outgoing-offer TTLs.</summary>
    public async ValueTask TouchAsync(string connectionId)
    {
        // FIX: the call document lives at c:{connId} — GET the real key (the old
        // script GETed the bare "c:" prefix, so member TTLs were never renewed
        // and calls older than the presence TTL lost their relay state).
        await EvalAsync(
            TouchPresenceLua,
            [UserKey(connectionId), CallKey(connectionId)],
            [(int)_presenceTtl.TotalSeconds, _p + "c:", _p + "u:"]).ConfigureAwait(false);

        await EvalAsync(
            TouchOffersLua,
            [OfrKey(connectionId)],
            [(int)_presenceTtl.TotalSeconds, connectionId, _p + "o:"]).ConfigureAwait(false);
    }

    // ── Inspection helpers (self-healing, index-driven) ──

    public async ValueTask<List<User>> SnapshotUsersAsync()
        => await GetUserListSnapshotAsync().ConfigureAwait(false);

    public async ValueTask<List<UserCall>> SnapshotCallsAsync()
    {
        var result = await EvalAsync(
            SnapshotCallsLua, [_idxCalls], [_p + "c:"]).ConfigureAwait(false);

        var calls = new List<UserCall>();
        foreach (var item in EnumerateResults(result))
        {
            calls.Add(Deserialize<CallDoc>(item.ToString()).ToCall());
        }

        return calls;
    }

    public async ValueTask<List<CallOffer>> SnapshotOffersAsync()
    {
        var result = await EvalAsync(
            SnapshotOffersLua, [_idxOffers], [_p + "o:"]).ConfigureAwait(false);

        var offers = new List<CallOffer>();
        foreach (var item in EnumerateResults(result))
        {
            offers.Add(Deserialize<CallOffer>(item.ToString()));
        }

        return offers;
    }

    public void Dispose()
    {
        if (_ownsMultiplexer)
        {
            _mux.Dispose();
        }
    }

    // Round-3 #3: EVALSHA-first script execution. The first call of each
    // script sends the full body (EVAL) and warms the server-side script
    // cache in the background; every later call sends only the 20-byte SHA1
    // digest (EVALSHA). A NOSCRIPT (server eviction / restart) transparently
    // falls back to a full EVAL once and re-warms.
    private readonly ConcurrentDictionary<string, byte[]?> _scriptSha = new(StringComparer.Ordinal);

    private async ValueTask<RedisResult> EvalAsync(string lua, RedisKey[] keys, RedisValue[] args)
    {
        if (_scriptSha.TryGetValue(lua, out var sha) && sha is not null)
        {
            try
            {
                return await _db.ScriptEvaluateAsync(sha, keys, args).ConfigureAwait(false);
            }
            catch (RedisServerException ex) when (ex.Message.Contains("NOSCRIPT", StringComparison.Ordinal))
            {
                _scriptSha[lua] = null; // fall through to EVAL + re-warm
            }
        }

        var result = await _db.ScriptEvaluateAsync(lua, keys, args).ConfigureAwait(false);

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var endpoint in _mux.GetEndPoints())
                {
                    var digest = await _mux.GetServer(endpoint).ScriptLoadAsync(lua).ConfigureAwait(false);
                    if (digest is not null && digest.Length > 0)
                    {
                        _scriptSha[lua] = digest;
                    }
                }
            }
            catch
            {
                // not connected yet — the next EVAL retries the warm
            }
        });

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsMultiplexer)
        {
            await _mux.DisposeAsync();
        }
    }

    // ── Internals ──

    private static IEnumerable<RedisResult> EnumerateResults(RedisResult result)
        => result.IsNull ? [] : ((RedisResult[]?)result ?? []);

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value);

    private static T Deserialize<T>(RedisValue value)
        => JsonSerializer.Deserialize<T>(value.ToString(), JsonOpts)!;

    private static T Deserialize<T>(string value)
        => JsonSerializer.Deserialize<T>(value, JsonOpts)!;

    private static List<User> ToUserList(RedisResult result)
    {
        var list = new List<User>();
        foreach (var item in EnumerateResults(result))
        {
            list.Add(Deserialize<User>(item.ToString()));
        }

        return list;
    }

    /// <summary>Wire shape of a call document stored per member.</summary>
    private sealed class CallDoc
    {
        public List<User> Users { get; set; } = [];

        /// <summary>CDR: ISO-8601 UTC start stamp embedded by TryStartCall.</summary>
        public string? Started { get; set; }

        public UserCall ToCall() => new() { Users = Users };
    }

    /// <summary>Decoded return of LeaveCallLua (CDR-aware teardown result).</summary>
    private sealed class LeaveWire
    {
        public List<User>? Peers { get; set; }

        public string? Started { get; set; }

        public bool Destroyed { get; set; }
    }
}
