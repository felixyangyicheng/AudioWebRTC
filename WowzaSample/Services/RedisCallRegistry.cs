using System.Text.Json;
using StackExchange.Redis;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Distributed <see cref="ICallRegistry"/> backed by Redis (perf/scale P15),
/// with crash self-healing (C1): every entity is its own key with a TTL, and
/// authenticated clients send periodic <see cref="WebRTCHub.Touch"/> heartbeats
/// that refresh the caller's user key plus their active call and outgoing
/// offers. If a server instance dies without running OnDisconnectedAsync, its
/// stale state simply expires instead of leaking forever.
///
/// Storage layout (inside the configured key prefix):
///   u:{connId}          -> JSON(User)            TTL = presence window
///   c:{connId}          -> JSON(callDoc)         one per member, TTL refreshed via Touch
///   o:{caller}|{callee} -> JSON(CallOffer)       TTL = offer window
/// Enumerations use KEYS inside Lua scripts (demo-scale collections).
/// </summary>
public sealed class RedisCallRegistry : ICallRegistry, IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private const string TryAddUserLua = """
        if redis.call('EXISTS', KEYS[1]) == 1 then
            redis.call('SET', KEYS[1], ARGV[2], 'EX', ARGV[3])
            return 1
        end
        local max = tonumber(ARGV[4])
        if max > 0 then
            local users = 0
            for _ in ipairs(redis.call('KEYS', KEYS[2] .. '*')) do users = users + 1 end
            if users >= max then return 0 end
        end
        redis.call('SET', KEYS[1], ARGV[2], 'EX', ARGV[3])
        return 1
        """;

    private const string TryStartCallLua = """
        if redis.call('EXISTS', KEYS[1]) == 1 or redis.call('EXISTS', KEYS[2]) == 1 then
            return 0
        end
        local call = cjson.encode({ users = { cjson.decode(ARGV[3]), cjson.decode(ARGV[4]) } })
        redis.call('SET', KEYS[1], call, 'EX', ARGV[1])
        redis.call('SET', KEYS[2], call, 'EX', ARGV[1])
        return 1
        """;

    private const string LeaveCallLua = """
        local v = redis.call('GET', KEYS[1])
        if not v then return {} end
        redis.call('DEL', KEYS[1])
        local call = cjson.decode(v)
        local peers = {}
        for _, u in ipairs(call.users) do
            if u.ConnectionId ~= ARGV[2] then
                redis.call('DEL', KEYS[2] .. u.ConnectionId)
                table.insert(peers, u)
            end
        end
        if #peers >= 2 then
            local nc = cjson.encode({ users = peers })
            for _, u in ipairs(peers) do redis.call('SET', KEYS[2] .. u.ConnectionId, nc, 'EX', ARGV[1]) end
        end
        return peers
        """;

    private const string TryAddOfferLua = """
        if redis.call('EXISTS', KEYS[1]) == 1 then
            return 1
        end
        local max = tonumber(ARGV[3])
        if max > 0 then
            local pending = 0
            for _ in ipairs(redis.call('KEYS', KEYS[2] .. ARGV[4] .. '|*')) do pending = pending + 1 end
            if pending >= max then return 0 end
        end
        redis.call('SET', KEYS[1], ARGV[2], 'EX', ARGV[5])
        return 1
        """;

    private const string RemoveOffersByCallerLua = """
        local removed = 0
        for _, k in ipairs(redis.call('KEYS', KEYS[1] .. ARGV[1] .. '|*')) do
            redis.call('DEL', k)
            removed = removed + 1
        end
        return removed
        """;

    private const string TouchLua = """
        local ttl = tonumber(ARGV[1])
        local refreshed = 0
        if redis.call('EXISTS', KEYS[1]) == 1 then
            redis.call('EXPIRE', KEYS[1], ttl)
            refreshed = refreshed + 1
        end
        if redis.call('EXISTS', KEYS[2]) == 1 then
            redis.call('EXPIRE', KEYS[2], ttl)
            redis.call('EXPIRE', KEYS[2] .. ARGV[2], ttl)
            refreshed = refreshed + 1
        end
        for _, k in ipairs(redis.call('KEYS', KEYS[3] .. ARGV[2] .. '|*')) do
            redis.call('EXPIRE', k, ttl)
        end
        return refreshed
        """;

    private const string SnapshotUsersLua = """
        local out = {}
        for _, k in ipairs(redis.call('KEYS', ARGV[1] .. '*')) do
            local s = redis.call('GET', k)
            if s then
                local u = cjson.decode(s)
                u.InCall = (redis.call('EXISTS', ARGV[2] .. u.ConnectionId) == 1)
                table.insert(out, cjson.encode(u))
            end
        end
        return out
        """;

    private readonly ConnectionMultiplexer _mux;
    private readonly IDatabase _db;
    private readonly string _userP;
    private readonly string _callP;
    private readonly string _offerP;
    private readonly int _maxUsers;
    private readonly int _maxOffersPerCaller;
    private readonly TimeSpan _presenceTtl;

    public RedisCallRegistry(
        string connectionString,
        string keyPrefix = "webrtc:",
        int maxUsers = 0,
        int maxPendingOffersPerCaller = 0,
        TimeSpan? presenceTtl = null)
    {
        _mux = ConnectionMultiplexer.Connect(connectionString);
        _db = _mux.GetDatabase();
        _userP = keyPrefix + "u:";
        _callP = keyPrefix + "c:";
        _offerP = keyPrefix + "o:";
        _maxUsers = maxUsers;
        _maxOffersPerCaller = maxPendingOffersPerCaller;
        // C1: presence window â€” comfortably above the 20 s Touch heartbeat.
        _presenceTtl = presenceTtl ?? TimeSpan.FromSeconds(120);
    }

    public async ValueTask<bool> TryAddUserAsync(User user)
    {
        var result = await _db.ScriptEvaluateAsync(
            TryAddUserLua,
            [_userP + user.ConnectionId, _userP + "*"],
            [user.ConnectionId, Serialize(user), (int)_presenceTtl.TotalSeconds, _maxUsers]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask RemoveUserAsync(string connectionId)
    {
        // Remove the presence key and any call keys held by this member.
        await _db.KeyDeleteAsync(_userP + connectionId).ConfigureAwait(false);
        await _db.ScriptEvaluateAsync(
            LeaveCallLua,
            [_callP + connectionId, _callP],
            [(int)_presenceTtl.TotalSeconds, connectionId]).ConfigureAwait(false);
    }

    public async ValueTask<User?> FindUserAsync(string connectionId)
    {
        var v = await _db.StringGetAsync(_userP + connectionId).ConfigureAwait(false);
        return v.IsNull ? null : Deserialize<User>(v);
    }

    public async ValueTask<List<User>> GetUserListSnapshotAsync()
    {
        var result = await _db.ScriptEvaluateAsync(
            SnapshotUsersLua,
            [],
            [_userP, _callP]).ConfigureAwait(false);
        return ToUserList(result);
    }

    public async ValueTask<bool> IsInCallAsync(string connectionId)
        => await _db.KeyExistsAsync(_callP + connectionId).ConfigureAwait(false);

    public async ValueTask<bool> AreInSameCallAsync(string connectionIdA, string connectionIdB)
    {
        var values = await _db.StringGetAsync(
            [_callP + connectionIdA, _callP + connectionIdB]).ConfigureAwait(false);
        if (values[0].IsNull || values[1].IsNull)
        {
            return false;
        }

        var callA = Deserialize<CallDoc>(values[0]);
        return callA.Users.Exists(u => u.ConnectionId == connectionIdB);
    }

    public async ValueTask<bool> TryAddOfferAsync(User caller, User callee)
    {
        var field = $"{caller.ConnectionId}|{callee.ConnectionId}";
        var result = await _db.ScriptEvaluateAsync(
            TryAddOfferLua,
            [_offerP + field, _offerP],
            [
                field,
                Serialize(new CallOffer { Caller = caller, Callee = callee }),
                _maxOffersPerCaller,
                caller.ConnectionId,
                (int)_presenceTtl.TotalSeconds,
            ]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask<int> RemoveOfferAsync(string callerId, string calleeId)
        => await _db.KeyDeleteAsync(_offerP + $"{callerId}|{calleeId}").ConfigureAwait(false) ? 1 : 0;

    public async ValueTask<int> RemoveOffersByCallerAsync(string callerId)
    {
        var result = await _db.ScriptEvaluateAsync(
            RemoveOffersByCallerLua, [_offerP], [$"{callerId}"]).ConfigureAwait(false);
        return (int)(long)result;
    }

    public async ValueTask<bool> TryStartCallAsync(User userA, User userB)
    {
        var result = await _db.ScriptEvaluateAsync(
            TryStartCallLua,
            [_callP + userA.ConnectionId, _callP + userB.ConnectionId],
            [
                (int)_presenceTtl.TotalSeconds,
                string.Empty, // ARGV[2] unused, keeps indices stable
                Serialize(userA),
                Serialize(userB),
            ]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask<List<User>> LeaveCallAsync(string connectionId)
    {
        var result = await _db.ScriptEvaluateAsync(
            LeaveCallLua,
            [_callP + connectionId, _callP],
            [(int)_presenceTtl.TotalSeconds, connectionId]).ConfigureAwait(false);
        return ToUserList(result);
    }

    /// <summary>C1 heartbeat: refresh TTLs on the member's presence, call and outgoing offers.</summary>
    public async ValueTask TouchAsync(string connectionId)
    {
        await _db.ScriptEvaluateAsync(
            TouchLua,
            [
                _userP + connectionId,
                _callP + connectionId,
                _offerP,
            ],
            [(int)_presenceTtl.TotalSeconds, connectionId]).ConfigureAwait(false);
    }

    // â”€â”€ Inspection helpers â”€â”€

    public async ValueTask<List<User>> SnapshotUsersAsync()
        => await GetUserListSnapshotAsync().ConfigureAwait(false);

    public async ValueTask<List<UserCall>> SnapshotCallsAsync()
    {
        var keys = await _db.ScriptEvaluateAsync(
            "return redis.call('KEYS', ARGV[1] .. '*')",
            [],
            [_callP]).ConfigureAwait(false);

        var seen = new HashSet<string>();
        var calls = new List<UserCall>();
        foreach (var item in EnumerateResults(keys))
        {
            var v = await _db.StringGetAsync((string?)item ?? string.Empty).ConfigureAwait(false);
            if (v.IsNull)
            {
                continue;
            }

            var s = v.ToString();
            if (seen.Add(s))
            {
                calls.Add(Deserialize<CallDoc>(s).ToCall());
            }
        }

        return calls;
    }

    public async ValueTask<List<CallOffer>> SnapshotOffersAsync()
    {
        var keys = await _db.ScriptEvaluateAsync(
            "return redis.call('KEYS', ARGV[1] .. '*')",
            [],
            [_offerP]).ConfigureAwait(false);

        var offers = new List<CallOffer>();
        foreach (var item in EnumerateResults(keys))
        {
            var v = await _db.StringGetAsync((string?)item ?? string.Empty).ConfigureAwait(false);
            if (!v.IsNull)
            {
                offers.Add(Deserialize<CallOffer>(v));
            }
        }

        return offers;
    }

    public void Dispose() => _mux.Dispose();

    // â”€â”€ Internals â”€â”€

    private static IEnumerable<RedisResult> EnumerateResults(RedisResult result)
        => result.IsNull ? [] : ((RedisResult[]?)result ?? []);

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value);

    private static T Deserialize<T>(RedisValue value)
        => JsonSerializer.Deserialize<T>(value.ToString(), JsonOpts)!;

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

        public UserCall ToCall() => new() { Users = Users };
    }
}
