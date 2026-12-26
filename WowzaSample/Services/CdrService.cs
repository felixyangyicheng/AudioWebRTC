using System.Text.Json;
using WowzaSample.Models;

namespace WowzaSample.Services;

/// <summary>A finished call, as recorded for billing/analytics (CDR).</summary>
/// <param name="Participants">Display names, in join order.</param>
/// <param name="StartedUtc">Establishment time.</param>
/// <param name="EndedUtc">Teardown time.</param>
/// <param name="EndReason">"hangup" (voluntary) or "disconnect" (connection lost).</param>
public sealed record CallRecord(
    IReadOnlyList<string> Participants,
    DateTime StartedUtc,
    DateTime EndedUtc,
    string EndReason)
{
    public double DurationSeconds => (EndedUtc - StartedUtc).TotalSeconds;
}

/// <summary>CDR sink: receives one record per destroyed call.</summary>
public interface ICdrWriter
{
    void Write(CallRecord record);

    /// <summary>Most recent completed calls (newest first) for the lobby panel.</summary>
    List<CallSummary> Recent(int take = 10);
}

/// <summary>
/// CDR storage in SQLite (server-side). Enabled by configuring
/// <c>Sqlite:Path</c>; otherwise a no-op sink keeps the hub side-effect free.
/// Schema auto-creates on first use; queries are parameterized and synchronous
/// (call teardown is a rare, tiny write).
/// </summary>
public static class CdrService
{
    public static ICdrWriter Create(string? sqlitePath, string? contentRoot, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(sqlitePath))
        {
            logger.LogInformation("CDR disabled (Sqlite:Path not set)");
            return new NullCdrWriter();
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
            return new NullCdrWriter();
        }
    }
}

public sealed class NullCdrWriter : ICdrWriter
{
    public static readonly NullCdrWriter Instance = new();

    public void Write(CallRecord record)
    {
    }

    public List<CallSummary> Recent(int take = 10) => [];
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
                recorded_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
            );
            CREATE INDEX IF NOT EXISTS ix_call_records_ended ON call_records (ended_utc DESC);
            """;
        cmd.ExecuteNonQuery();
        _initialized = true;
    }

    private Microsoft.Data.Sqlite.SqliteConnection Open()
    {
        var conn = new Microsoft.Data.Sqlite.SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public void Write(CallRecord record)
    {
        lock (_gate)
        {
            if (!_initialized)
            {
                return;
            }

            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO call_records (participants, started_utc, ended_utc, duration_seconds, end_reason)
                    VALUES ($p, $s, $e, $d, $r)
                    """;
                cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(record.Participants));
                cmd.Parameters.AddWithValue("$s", record.StartedUtc.ToString("O"));
                cmd.Parameters.AddWithValue("$e", record.EndedUtc.ToString("O"));
                cmd.Parameters.AddWithValue("$d", record.DurationSeconds);
                cmd.Parameters.AddWithValue("$r", record.EndReason);
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                // A CDR failure must never take down signaling.
                _logger.LogWarning(ex, "CDR write failed ({Participants})", string.Join(",", record.Participants));
            }
        }
    }

    /// <summary>Most recent completed calls (for the lobby panel).</summary>
    public List<CallSummary> Recent(int take = 10)
    {
        lock (_gate)
        {
            if (!_initialized)
            {
                return [];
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

                return list;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CDR read failed");
                return [];
            }
        }
    }

    public void Dispose()
    {
    }
}
