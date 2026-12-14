using Npgsql;
using System.Text.Json;

namespace WebUtau.ServiceCore;

public record PublishedVoicebank(string Id, string Name, string SingerType = "DiffSinger");
public record JobCommandRecord(string JobId, long Revision, string CommandType, JsonElement Payload);
public record PhraseSnapshot(int Index, double StartMs, double DurationMs, string Status, string? Key);

public sealed record InternetJobRecord(string JobId, string OwnerId, string SingerId, string? Language,
    string MidiKey, string? InitialNotes) {
    public string Status { get; init; } = "queued";
    public string? Progress { get; init; }
    public string? Error { get; init; }
    public string? WorkerId { get; init; }
    public long Revision { get; init; }
    public long Version { get; init; }
    public PhraseSnapshot[]? Phrases { get; init; }
    public JsonElement? Pitch { get; init; }
    public JsonElement? Phonemes { get; init; }
    public string? OutputKey { get; init; }
    public JobCommandRecord? Pending { get; init; }
    public JsonElement? EditResponse { get; init; }
    public string? EditError { get; init; }
    public string? PreviousStatus { get; init; }
    public bool Active => Status is "queued" or "preparing" or "rendering";
}

public sealed class PostgresJobRepository(ServiceRuntimeOptions options) : IAsyncDisposable {
    private readonly NpgsqlDataSource source = NpgsqlDataSource.Create(options.PostgresConnectionString);
    public ValueTask DisposeAsync() => source.DisposeAsync();

    public async Task EnsureSchemaAsync() {
        await using var cmd = source.CreateCommand("""
            BEGIN;
            SELECT pg_advisory_xact_lock(3851038520);
            CREATE TABLE IF NOT EXISTS webutau_jobs (
                job_id text PRIMARY KEY, owner_id text NOT NULL, version bigint NOT NULL DEFAULT 0,
                snapshot jsonb NOT NULL, expires_at timestamptz NOT NULL);
            CREATE INDEX IF NOT EXISTS webutau_expiry ON webutau_jobs(expires_at);
            CREATE TABLE IF NOT EXISTS webutau_job_commands (
                job_id text REFERENCES webutau_jobs ON DELETE CASCADE, revision bigint NOT NULL,
                command_type text NOT NULL, payload_json jsonb NOT NULL, PRIMARY KEY(job_id, revision));
            COMMIT;
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task PingAsync() {
        await using var cmd = source.CreateCommand("SELECT 1");
        await cmd.ExecuteScalarAsync();
    }

    private NpgsqlCommand Command(string sql, params object[] args) {
        var cmd = source.CreateCommand(sql);
        foreach (var arg in args) cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
        return cmd;
    }

    public async Task CreateAsync(InternetJobRecord job) {
        await using var cmd = Command("""
            INSERT INTO webutau_jobs(job_id,owner_id,snapshot,expires_at)
            VALUES ($1,$2,$3::jsonb,now()+$4::interval)
            """, job.JobId, job.OwnerId, JsonSerializer.Serialize(job), TimeSpan.FromHours(options.JobRetentionHours));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<InternetJobRecord?> GetAsync(string id, string owner) {
        await using var cmd = Command("""
            SELECT snapshot::text FROM webutau_jobs WHERE job_id=$1 AND owner_id=$2 AND expires_at>now()
            """, id, owner);
        return await cmd.ExecuteScalarAsync() is string json ? JsonSerializer.Deserialize<InternetJobRecord>(json) : null;
    }

    // 版本号同时隔离并发编辑、过期的执行者及删除操作。只有成功应用的编辑进入重放历史。
    public async Task<InternetJobRecord?> SaveAsync(InternetJobRecord job, JobCommandRecord? applied = null) {
        var updated = job with { Version = job.Version + 1 };
        const string change = """
            UPDATE webutau_jobs SET version=version+1,snapshot=$4::jsonb,expires_at=now()+$5::interval
            WHERE job_id=$1 AND owner_id=$2 AND version=$3 AND expires_at>now()
            """;
        var sql = applied == null ? change : $"""
            WITH changed AS ({change} RETURNING job_id)
            INSERT INTO webutau_job_commands(job_id,revision,command_type,payload_json)
            SELECT job_id,$6,$7,$8::jsonb FROM changed
            """;
        await using var cmd = Command(sql, job.JobId, job.OwnerId, job.Version, JsonSerializer.Serialize(updated),
            TimeSpan.FromHours(options.JobRetentionHours));
        if (applied != null) {
            cmd.Parameters.Add(new NpgsqlParameter { Value = applied.Revision });
            cmd.Parameters.Add(new NpgsqlParameter { Value = applied.CommandType });
            cmd.Parameters.Add(new NpgsqlParameter { Value = applied.Payload.GetRawText() });
        }
        return await cmd.ExecuteNonQueryAsync() == 1 ? updated : null;
    }

    public async Task<List<JobCommandRecord>> CommandsAsync(InternetJobRecord job) {
        await using var cmd = Command("""
            SELECT revision,command_type,payload_json::text FROM webutau_job_commands
            JOIN webutau_jobs USING(job_id) WHERE job_id=$1 AND owner_id=$2 ORDER BY revision
            """, job.JobId, job.OwnerId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<JobCommandRecord>();
        while (await reader.ReadAsync())
            rows.Add(new(job.JobId, reader.GetInt64(0), reader.GetString(1), JsonSerializer.Deserialize<JsonElement>(reader.GetString(2))));
        return rows;
    }

    public async Task<List<(string Id,string Owner)>> ExpiredAsync() {
        await using var cmd = source.CreateCommand("SELECT job_id,owner_id FROM webutau_jobs WHERE expires_at<=now() LIMIT 100");
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<(string,string)>();
        while (await reader.ReadAsync()) rows.Add((reader.GetString(0),reader.GetString(1)));
        return rows;
    }

    public async Task<bool> EditReadyAsync(string id, string owner) {
        await using var cmd = Command("""
            SELECT snapshot->>'Pending' IS NULL FROM webutau_jobs WHERE job_id=$1 AND owner_id=$2 AND expires_at>now()
            """, id, owner);
        return await cmd.ExecuteScalarAsync() is not false;
    }

    public async Task<bool> ExpireAsync(string id, string owner) {
        await using var cmd = Command("UPDATE webutau_jobs SET expires_at=now() WHERE job_id=$1 AND owner_id=$2", id, owner);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task<bool> DeleteAsync(string id, string owner) {
        await using var cmd = Command("DELETE FROM webutau_jobs WHERE job_id=$1 AND owner_id=$2", id, owner);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }
}
