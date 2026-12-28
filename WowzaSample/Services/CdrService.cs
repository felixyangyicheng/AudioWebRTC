using System.Text.Json;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>A finished call, as recorded for billing/analytics (CDR).</summary>
/// <param name="Participants">Display names, in join order.</param>
/// <param name="StartedUtc">Establishment time.</param>
/// <param name="EndedUtc">Teardown time.</param>
/// <param name="EndReason">"hangup" (voluntary) or "disconnect" (connection lost).</param>
/// <param name="QualityJson">#13: client-reported media quality at teardown
/// (avg RTT / peak loss / mean bitrate JSON); null when no samples existed.</param>
public sealed record CallRecord(
    IReadOnlyList<string> Participants,
    DateTime StartedUtc,
    DateTime EndedUtc,
    string EndReason,
    string? QualityJson = null)
{
    public double DurationSeconds => (EndedUtc - StartedUtc).TotalSeconds;
}

/// <summary>CDR sink: receives one record per destroyed call.</summary>
public interface ICdrWriter
{
    ValueTask WriteAsync(CallRecord record);

    /// <summary>Most recent completed calls (newest first) for the lobby panel.</summary>
    ValueTask<List<CallSummary>> RecentAsync(int take = 10);

    /// <summary>B12: readiness probe for /health (true when the sink is usable
    /// — including the deliberate no-op sink).</summary>
    ValueTask<bool> ProbeAsync();
}

/// <summary>
/// CDR storage in SQLite (server-side). Enabled by configuring
/// <c>Sqlite:Path</c>; otherwise a no-op sink keeps the hub side-effect free.
/// Schema auto-creates on first use; queries are parameterized and synchronous
/// (call teardown is a rare, tiny write).
/// </summary>
internal static class CdrService
{
    public static ICdrWriter Create(string? sqlitePath, string? contentRoot, ILogger logger)
        => Create(sqlitePath, contentRoot, logger, postgresConnectionString: null);

    /// <summary>N1: PostgreSQL wins when configured — required for multi-instance
    /// deployments where per-node SQLite files would fragment the records.</summary>
    public static ICdrWriter Create(string? sqlitePath, string? contentRoot, ILogger logger,
        string? postgresConnectionString)
    {
        if (!string.IsNullOrWhiteSpace(postgresConnectionString))
        {
            try
            {
                return new PostgresCdrWriter(postgresConnectionString, logger);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "CDR PostgreSQL init failed; call records disabled");
                return NullCdrWriter.Instance;
            }
        }

        if (string.IsNullOrWhiteSpace(sqlitePath))
        {
            logger.LogInformation("CDR disabled (Sqlite:Path not set)");
            return NullCdrWriter.Instance;
        }

        var fullPath = Path.IsPathRooted(sqlitePath)
            ? sqlitePath
            : Path.Combine(contentRoot ?? AppContext.BaseDirectory, sqlitePath);

        try
        {
            return new SqliteCdrWriter(fullPath, logger);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "CDR SQLite init failed at {Path}; call records disabled", fullPath);
            return NullCdrWriter.Instance;
        }
    }
}

internal sealed class NullCdrWriter : ICdrWriter
{
    public static readonly NullCdrWriter Instance = new();

    public ValueTask WriteAsync(CallRecord record) => default;

    public ValueTask<List<CallSummary>> RecentAsync(int take = 10) => new([]);

    public ValueTask<bool> ProbeAsync() => new(true); // disabled == healthy-by-design
}

internal sealed class SqliteCdrWriter : ICdrWriter, IDisposable
{
    private readonly string _connectionString;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private bool _initialized;

    public SqliteCdrWriter(string databasePath, ILogger logger)
    {
        _connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            // No pooling: connections open/close per rare write/read and must
            // release the file handle immediately (tests clean up temp DBs).
            Pooling = false,
        }.ToString();
        _logger = logger;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS call_records (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                participants TEXT NOT NULL,
                started_utc TEXT NOT NULL,
                ended_utc TEXT NOT NULL,
                duration_seconds REAL NOT NULL,
                end_reason TEXT NOT NULL,
                recorded_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
                quality TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_call_records_ended ON call_records (ended_utc DESC);
            """;
        cmd.ExecuteNonQuery();

        // #13: in-place upgrade for databases created before the quality column.
        using var upgrade = conn.CreateCommand();
        upgrade.CommandText = "ALTER TABLE call_records ADD COLUMN quality TEXT";
        try
        {
            upgrade.ExecuteNonQuery(); // SQLite has no ADD COLUMN IF NOT EXISTS
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // duplicate column — table already current
        }

        _initialized = true;
    }

    private Microsoft.Data.Sqlite.SqliteConnection Open()
    {
        var conn = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    // B11: the async surface stays synchronous INSIDE these two bodies — the
    // writes are rare, single-statement and file-locked; there is nothing to
    // await. Implementations that DO hit the network (Postgres) use it for real.
    public ValueTask WriteAsync(CallRecord record)
    {
        lock (_gate)
        {
            if (!_initialized)
            {
                return default;
            }

            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO call_records (participants, started_utc, ended_utc, duration_seconds, end_reason, quality)
                    VALUES ($p, $s, $e, $d, $r, $q)
                    """;
                cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(record.Participants));
                cmd.Parameters.AddWithValue("$s", record.StartedUtc.ToString("O"));
                cmd.Parameters.AddWithValue("$e", record.EndedUtc.ToString("O"));
                cmd.Parameters.AddWithValue("$d", record.DurationSeconds);
                cmd.Parameters.AddWithValue("$r", record.EndReason);
                cmd.Parameters.AddWithValue("$q", (object?)record.QualityJson ?? DBNull.Value); // #13
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                // A CDR failure must never take down signaling.
                _logger.LogWarning(ex, "CDR write failed ({Participants})", string.Join(",", record.Participants));
            }
        }

        return default;
    }

    /// <summary>Most recent completed calls (for the lobby panel).</summary>
    public ValueTask<List<CallSummary>> RecentAsync(int take = 10)
    {
        lock (_gate)
        {
            if (!_initialized)
            {
                return new([]);
            }

            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT participants, ended_utc, duration_seconds, end_reason
                    FROM call_records ORDER BY ended_utc DESC LIMIT $n
                    """;
                cmd.Parameters.AddWithValue("$n", take);

                var list = new List<CallSummary>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var names = JsonSerializer.Deserialize<List<string>>(reader.GetString(0)) ?? [];
                    list.Add(new CallSummary(
                        names,
                        DateTime.Parse(reader.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        reader.GetDouble(2),
                        reader.GetString(3)));
                }

                return new(list);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CDR read failed");
                return new([]);
            }
        }
    }

    public void Dispose()
    {
    }

    public ValueTask<bool> ProbeAsync()
    {
        try
        {
            if (!_initialized)
            {
                return new(false);
            }

            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.ExecuteScalar();
            return new(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CDR probe failed");
            return new(false);
        }
    }
}

/// <summary>
/// N1: PostgreSQL CDR sink. One table shared by all app instances; timestamps
/// stored as timestamptz, participants as jsonb. Schema auto-creates; writes
/// are async and never allowed to fault signaling (failures log + swallow).
/// </summary>
internal sealed class PostgresCdrWriter : ICdrWriter, IAsyncDisposable
{
    private readonly Npgsql.NpgsqlDataSource _dataSource;
    private readonly string _table;
    private readonly ILogger _logger;

    public PostgresCdrWriter(string connectionString, ILogger logger, string table = "call_records")
    {
        // Table name is config/test-scoped, never user input; still quoted.
        if (!System.Text.RegularExpressions.Regex.IsMatch(table, "^[A-Za-z_][A-Za-z0-9_]*$"))
        {
            throw new ArgumentException("invalid CDR table name", nameof(table));
        }

        _dataSource = Npgsql.NpgsqlDataSource.Create(connectionString);
        _table = table;
        _logger = logger;
        EnsureSchemaAsync().GetAwaiter().GetResult();
    }

    private async Task EnsureSchemaAsync()
    {
        await using var cmd = _dataSource.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS "{_table}" (
                id BIGSERIAL PRIMARY KEY,
                participants JSONB NOT NULL,
                started_utc TIMESTAMPTZ NOT NULL,
                ended_utc TIMESTAMPTZ NOT NULL,
                duration_seconds DOUBLE PRECISION NOT NULL,
                end_reason TEXT NOT NULL,
                recorded_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
                quality TEXT
            );
            CREATE INDEX IF NOT EXISTS "ix_{_table}_ended" ON "{_table}" (ended_utc DESC);
            """);
        await cmd.ExecuteNonQueryAsync();

        // #13: in-place upgrade for tables created before the quality column.
        await using var upgrade = _dataSource.CreateCommand($"""
            ALTER TABLE "{_table}" ADD COLUMN IF NOT EXISTS quality TEXT
            """);
        await upgrade.ExecuteNonQueryAsync();
    }

    // B11: TRUE async now — the hub awaits these; the old sync-over-async
    // (GetAwaiter().GetResult() / Task.Run) blocked a request thread per write.
    public ValueTask WriteAsync(CallRecord record) => new(WriteCoreAsync(record));

    private async Task WriteCoreAsync(CallRecord record)
    {
        try
        {
            await using var cmd = _dataSource.CreateCommand($"""
                INSERT INTO "{_table}" (participants, started_utc, ended_utc, duration_seconds, end_reason, quality)
                VALUES ($1, $2, $3, $4, $5, $6)
                """);
            cmd.Parameters.AddWithValue(JsonSerializer.Serialize(record.Participants));
            cmd.Parameters.AddWithValue(record.StartedUtc);
            cmd.Parameters.AddWithValue(record.EndedUtc);
            cmd.Parameters.AddWithValue(record.DurationSeconds);
            cmd.Parameters.AddWithValue(record.EndReason);
            cmd.Parameters.AddWithValue((object?)record.QualityJson ?? DBNull.Value); // #13
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CDR write failed ({Participants})", string.Join(",", record.Participants));
        }
    }

    public ValueTask<List<CallSummary>> RecentAsync(int take = 10) => new(RecentCoreAsync(take));

    private async Task<List<CallSummary>> RecentCoreAsync(int take)
    {
        try
        {
            await using var cmd = _dataSource.CreateCommand($"""
                SELECT participants, ended_utc, duration_seconds, end_reason
                FROM "{_table}" ORDER BY ended_utc DESC LIMIT $1
                """);
            cmd.Parameters.AddWithValue(take);

            var list = new List<CallSummary>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var names = JsonSerializer.Deserialize<List<string>>(reader.GetString(0)) ?? [];
                list.Add(new CallSummary(
                    names,
                    reader.GetFieldValue<DateTime>(1).ToUniversalTime(),
                    reader.GetDouble(2),
                    reader.GetString(3)));
            }

            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CDR read failed");
            return [];
        }
    }

    public async ValueTask DisposeAsync() => await _dataSource.DisposeAsync();

    public async ValueTask<bool> ProbeAsync()
    {
        try
        {
            await using var cmd = _dataSource.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CDR probe failed");
            return false;
        }
    }
}
