using System.Text.Json;
using StackExchange.Redis;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>
/// Distributed <see cref="ICallRegistry"/> backed by Redis (perf/scale P15).
/// Every compound operation (busy-check + call creation, leave-call teardown,
/// offer consumption, snapshot with InCall flags) runs as ONE atomic Lua
/// script server-side, so multiple app instances share one consistent view of
/// hub state — the in-process lock of <see cref="CallRegistry"/> is replaced
/// by Redis script atomicity.
///
/// Storage layout (all inside the configured key prefix):
///   users  : HASH connectionId -> JSON(User)
///   calls  : HASH memberConnId -> JSON({users:[User,...]})  (one identical entry per member)
///   offers : HASH "callerId|calleeId" -> JSON(CallOffer)
/// </summary>
public sealed class RedisCallRegistry : ICallRegistry, IDisposable
{
    // Lua cjson round-trips the C# JSON exactly; member names are matched with
    // PropertyNameCaseInsensitive on this side.
    private const string TryStartCallLua = """
        if redis.call('HEXISTS', KEYS[1], ARGV[1]) == 1 or redis.call('HEXISTS', KEYS[1], ARGV[2]) == 1 then
            return 0
        end
        local call = cjson.encode({ users = { cjson.decode(ARGV[3]), cjson.decode(ARGV[4]) } })
        redis.call('HSET', KEYS[1], ARGV[1], call)
        redis.call('HSET', KEYS[1], ARGV[2], call)
        return 1
        """;

    private const string LeaveCallLua = """
        local v = redis.call('HGET', KEYS[1], ARGV[1])
        if not v then return {} end
        redis.call('HDEL', KEYS[1], ARGV[1])
        local call = cjson.decode(v)
        local peers = {}
        for _, u in ipairs(call.users) do
            if u.ConnectionId ~= ARGV[1] then
                redis.call('HDEL', KEYS[1], u.ConnectionId)
                table.insert(peers, u)
            end
        end
        if #peers >= 2 then
            local nc = cjson.encode({ users = peers })
            for _, u in ipairs(peers) do redis.call('HSET', KEYS[1], u.ConnectionId, nc) end
        end
        return peers
        """;

    private const string RemoveOffersByCallerLua = """
        local removed = 0
        for _, k in ipairs(redis.call('HKEYS', KEYS[1])) do
            if string.sub(k, 1, #ARGV[1]) == ARGV[1] then
                redis.call('HDEL', KEYS[1], k)
                removed = removed + 1
            end
        end
        return removed
        """;

    private const string SnapshotListWithInCallLua = """
        local vals = redis.call('HVALS', KEYS[1])
        for i, s in ipairs(vals) do
            local u = cjson.decode(s)
            u.InCall = (redis.call('HEXISTS', KEYS[2], u.ConnectionId) == 1)
            vals[i] = cjson.encode(u)
        end
        return vals
        """;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private const string TryAddUserLua = """
        if redis.call('HEXISTS', KEYS[1], ARGV[1]) == 1 then
            redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
            return 1
        end
        local max = tonumber(ARGV[3])
        if max > 0 and redis.call('HLEN', KEYS[1]) >= max then
            return 0
        end
        redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
        return 1
        """;

    private const string TryAddOfferLua = """
        if redis.call('HEXISTS', KEYS[1], ARGV[1]) == 1 then
            return 1
        end
        local max = tonumber(ARGV[3])
        if max > 0 then
            local pending = 0
            for _, k in ipairs(redis.call('HKEYS', KEYS[1])) do
                if string.sub(k, 1, #ARGV[2]) == ARGV[2] then pending = pending + 1 end
            end
            if pending >= max then return 0 end
        end
        redis.call('HSET', KEYS[1], ARGV[1], cjson.encode(cjson.decode(ARGV[4])))
        return 1
        """;

    private readonly ConnectionMultiplexer _mux;
    private readonly IDatabase _db;
    private readonly RedisKey _users;
    private readonly RedisKey _calls;
    private readonly RedisKey _offers;
    private readonly int _maxUsers;
    private readonly int _maxOffersPerCaller;

    public RedisCallRegistry(string connectionString, string keyPrefix = "webrtc:",
        int maxUsers = 0, int maxPendingOffersPerCaller = 0)
    {
        _mux = ConnectionMultiplexer.Connect(connectionString);
        _db = _mux.GetDatabase();
        _users = keyPrefix + "users";
        _calls = keyPrefix + "calls";
        _offers = keyPrefix + "offers";
        _maxUsers = maxUsers;
        _maxOffersPerCaller = maxPendingOffersPerCaller;
    }

    // ── Simple operations map directly to hash commands ──

    public async ValueTask<bool> TryAddUserAsync(User user)
    {
        var result = await _db.ScriptEvaluateAsync(
            TryAddUserLua, [_users], [user.ConnectionId, Serialize(user), _maxUsers]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask RemoveUserAsync(string connectionId)
        => await _db.HashDeleteAsync(_users, connectionId).ConfigureAwait(false);

    public async ValueTask<User?> FindUserAsync(string connectionId)
    {
        var v = await _db.HashGetAsync(_users, connectionId).ConfigureAwait(false);
        return v.IsNull ? null : Deserialize<User>(v);
    }

    public async ValueTask<List<User>> GetUserListSnapshotAsync()
    {
        var result = await _db.ScriptEvaluateAsync(
            SnapshotListWithInCallLua, [_users, _calls]).ConfigureAwait(false);
        return ToUserList(result);
    }

    public async ValueTask<bool> IsInCallAsync(string connectionId)
        => await _db.HashExistsAsync(_calls, connectionId).ConfigureAwait(false);

    public async ValueTask<bool> AreInSameCallAsync(string connectionIdA, string connectionIdB)
    {
        var values = await _db.HashGetAsync(_calls, [connectionIdA, connectionIdB]).ConfigureAwait(false);
        if (values[0].IsNull || values[1].IsNull)
        {
            return false;
        }

        var callA = Deserialize<CallDoc>(values[0]);
        return callA.Users.Exists(u => u.ConnectionId == connectionIdB);
    }

    public async ValueTask<bool> TryAddOfferAsync(User caller, User callee)
    {
        var result = await _db.ScriptEvaluateAsync(
            TryAddOfferLua,
            [_offers],
            [
                OfferField(caller.ConnectionId, callee.ConnectionId),
                $"{caller.ConnectionId}|",
                _maxOffersPerCaller,
                Serialize(new CallOffer { Caller = caller, Callee = callee }),
            ]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask<int> RemoveOfferAsync(string callerId, string calleeId)
        => await _db.HashDeleteAsync(_offers, OfferField(callerId, calleeId)).ConfigureAwait(false) ? 1 : 0;

    public async ValueTask<int> RemoveOffersByCallerAsync(string callerId)
    {
        var result = await _db.ScriptEvaluateAsync(
            RemoveOffersByCallerLua, [_offers], [$"{callerId}|"]).ConfigureAwait(false);
        return (int)(long)result;
    }

    public async ValueTask<bool> TryStartCallAsync(User userA, User userB)
    {
        var result = await _db.ScriptEvaluateAsync(
            TryStartCallLua,
            [_calls],
            [userA.ConnectionId, userB.ConnectionId, Serialize(userA), Serialize(userB)]).ConfigureAwait(false);
        return (long)result == 1;
    }

    public async ValueTask<List<User>> LeaveCallAsync(string connectionId)
    {
        var result = await _db.ScriptEvaluateAsync(
            LeaveCallLua, [_calls], [connectionId]).ConfigureAwait(false);
        return ToUserList(result);
    }

    // ── Inspection helpers ──

    public async ValueTask<List<User>> SnapshotUsersAsync()
    {
        var entries = await _db.HashValuesAsync(_users).ConfigureAwait(false);
        return entries.Select(v => Deserialize<User>(v)).ToList();
    }

    public async ValueTask<List<UserCall>> SnapshotCallsAsync()
    {
        var entries = await _db.HashValuesAsync(_calls).ConfigureAwait(false);
        var seen = new HashSet<string>();
        var calls = new List<UserCall>();
        foreach (var v in entries)
        {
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
        var entries = await _db.HashValuesAsync(_offers).ConfigureAwait(false);
        return entries.Select(v => Deserialize<CallOffer>(v)).ToList();
    }

    public void Dispose() => _mux.Dispose();

    // ── Internals ──

    private static string OfferField(string callerId, string calleeId) => $"{callerId}|{calleeId}";

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value);

    private static T Deserialize<T>(RedisValue value)
        => JsonSerializer.Deserialize<T>(value.ToString(), JsonOpts)!;

    private static List<User> ToUserList(RedisResult result)
    {
        if (result.IsNull)
        {
            return [];
        }

        var items = (RedisResult[]?)result;
        if (items is null)
        {
            return [];
        }

        var list = new List<User>(items.Length);
        foreach (var item in items)
        {
            list.Add(Deserialize<User>(item.ToString()));
        }

        return list;
    }

    /// <summary>Wire shape of a call document stored under both member fields.</summary>
    private sealed class CallDoc
    {
        public List<User> Users { get; set; } = [];

        public UserCall ToCall() => new() { Users = Users };
    }
}
