using Npgsql;
using System.Text.Json;

namespace WebUtau.ServiceCore;

public record PublishedVoicebank(string Id, string Name, string SingerType = "DiffSinger");
public record JobCommandRecord(string JobId, long Revision, string CommandType, JsonElement Payload) {
    public Guid CommandId { get; init; } = Guid.NewGuid();
}
public record EditOutcome(string Status, JsonElement? Response, string? Error);
public record PhraseSnapshot(int Index, double StartMs, double DurationMs, string Status, string? Key);

public sealed record JobDetails(string PitchJson, string? PhonemesJson);

public sealed record InternetJobRecord(string JobId, string OwnerId, string SingerId, string? Language,
    string MidiKey, string? InitialNotes) {
    public string Status { get; init; } = "queued";
    public string? Progress { get; init; }
    public string? Error { get; init; }
    public string? WorkerId { get; init; }
    public long Revision { get; init; }
    public long Version { get; init; }
    public PhraseSnapshot[]? Phrases { get; init; }
    public string? OutputKey { get; init; }
    public JobCommandRecord? Pending { get; init; }
    // 编辑结果可能含整曲音高，已单独保存在命令表。
    [System.Text.Json.Serialization.JsonIgnore]
    public JsonElement? EditResponse { get; init; }
    public string? EditError { get; init; }
    public string? PreviousStatus { get; init; }
    public InternetJobRecord? RestoreEdit(Guid commandId, bool expired) =>
        Pending?.CommandId != commandId ? null : this with {
            Pending = null, Status = PreviousStatus!, PreviousStatus = null, Progress = null,
            EditError = expired ? "edit_timeout" : "edit_failed"
        };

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
            ALTER TABLE webutau_jobs ADD COLUMN IF NOT EXISTS updated_at timestamptz NOT NULL DEFAULT now();
            ALTER TABLE webutau_jobs
                ADD COLUMN IF NOT EXISTS pitch_json jsonb,
                ADD COLUMN IF NOT EXISTS phonemes_json jsonb;
            UPDATE webutau_jobs SET
                pitch_json=coalesce(NULLIF(snapshot->'Pitch','null'::jsonb),pitch_json),
                phonemes_json=coalesce(NULLIF(snapshot->'Phonemes','null'::jsonb),phonemes_json),
                snapshot=snapshot - 'Pitch' - 'Phonemes' - 'EditResponse'
            WHERE snapshot ? 'Pitch' OR snapshot ? 'Phonemes' OR snapshot ? 'EditResponse';
            CREATE TABLE IF NOT EXISTS webutau_job_commands (
                job_id text REFERENCES webutau_jobs ON DELETE CASCADE, revision bigint NOT NULL,
                command_type text NOT NULL, payload_json jsonb NOT NULL);
            ALTER TABLE webutau_job_commands
                ADD COLUMN IF NOT EXISTS command_id uuid NOT NULL DEFAULT gen_random_uuid(),
                ADD COLUMN IF NOT EXISTS status text NOT NULL DEFAULT 'applied'
                    CHECK (status IN ('pending','applied','expired','failed')),
                ADD COLUMN IF NOT EXISTS created_at timestamptz NOT NULL DEFAULT now(),
                ADD COLUMN IF NOT EXISTS response jsonb,
                ADD COLUMN IF NOT EXISTS error text;
            -- 失败和过期的尝试不占用下一次成功编辑的版本号。
            ALTER TABLE webutau_job_commands DROP CONSTRAINT IF EXISTS webutau_job_commands_pkey;
            CREATE UNIQUE INDEX IF NOT EXISTS webutau_command_id ON webutau_job_commands(command_id);
            CREATE UNIQUE INDEX IF NOT EXISTS webutau_applied_revision ON webutau_job_commands(job_id,revision)
                WHERE status='applied';
            CREATE UNIQUE INDEX IF NOT EXISTS webutau_pending_job ON webutau_job_commands(job_id) WHERE status='pending';
            -- 旧快照的待执行命令没有标识，升级后恢复到最近一次已提交状态。
            UPDATE webutau_jobs SET version=version+1, snapshot=snapshot || jsonb_build_object(
                'Version',version+1,'Status',snapshot->>'PreviousStatus','PreviousStatus',NULL,
                'Progress',NULL,'Pending',NULL,'EditError','edit_timeout')
            WHERE snapshot->>'Pending' IS NOT NULL AND snapshot#>>'{Pending,CommandId}' IS NULL;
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

    public Task<string?> GetPitchAsync(string id, string owner, CancellationToken ct = default) =>
        ReadDetailAsync(id, owner, "pitch_json", ct);

    public Task<string?> GetPhonemesAsync(string id, string owner, CancellationToken ct = default) =>
        ReadDetailAsync(id, owner, "phonemes_json", ct);

    private async Task<string?> ReadDetailAsync(string id, string owner, string column, CancellationToken ct) {
        await using var cmd = Command($"""
            SELECT {column}::text FROM webutau_jobs WHERE job_id=$1 AND owner_id=$2 AND expires_at>now()
            """, id, owner);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public Task<InternetJobRecord?> QueueEditAsync(InternetJobRecord job, JobCommandRecord command) =>
        SaveAsync(job with {
            Pending = command, Status = "queued", PreviousStatus = job.Status, EditResponse = null, EditError = null
        }, command, "pending");

    // 先按版本锁住任务行，再更新命令。命令已过期或被其他执行者处理时，整个事务回滚。
    public async Task<InternetJobRecord?> SaveAsync(InternetJobRecord job, JobCommandRecord? command = null,
        string status = "applied", JobDetails? details = null) {
        var updated = job with { Version = job.Version + 1, EditResponse = null };
        await using var connection = await source.OpenConnectionAsync();
        await using var tx = command == null ? null : await connection.BeginTransactionAsync();
        // 仅发布新预测时替换正文，与快照共用版本检查和事务。进度更新不触碰正文列。
        var detailUpdate = details == null ? "" : ",pitch_json=$6::jsonb,phonemes_json=NULLIF($7::jsonb,'null'::jsonb)";
        await using var change = new NpgsqlCommand($"""
            UPDATE webutau_jobs SET version=version+1,snapshot=$4::jsonb,expires_at=now()+$5::interval,updated_at=now(){detailUpdate}
            WHERE job_id=$1 AND owner_id=$2 AND version=$3 AND expires_at>now()
            """, connection, tx);
        foreach (var arg in new object[] { job.JobId, job.OwnerId, job.Version, JsonSerializer.Serialize(updated),
            TimeSpan.FromHours(options.JobRetentionHours) })
            change.Parameters.Add(new NpgsqlParameter { Value = arg });
        if (details != null) {
            change.Parameters.Add(new NpgsqlParameter { Value = details.PitchJson });
            change.Parameters.Add(new NpgsqlParameter { Value = details.PhonemesJson ?? "null" });
        }
        if (await change.ExecuteNonQueryAsync() != 1) return null;
        if (command != null) {
            var insert = status == "pending";
            await using var edit = new NpgsqlCommand(insert ? """
                INSERT INTO webutau_job_commands(job_id,command_id,revision,status,command_type,payload_json)
                VALUES ($1,$2,$3,$4,$5,$6::jsonb)
                """ : """
                UPDATE webutau_job_commands SET status=$4,error=NULLIF($5,''),response=$6::jsonb
                WHERE job_id=$1 AND command_id=$2 AND revision=$3 AND status='pending'
                    AND ($4 <> 'applied' OR created_at + interval '60 seconds' > clock_timestamp())
                """, connection, tx);
            foreach (var arg in new object[] { job.JobId, command.CommandId, command.Revision, status,
                insert ? command.CommandType : job.EditError ?? "",
                insert ? command.Payload.GetRawText() : job.EditResponse?.GetRawText() ?? "null" })
                edit.Parameters.Add(new NpgsqlParameter { Value = arg });
            if (await edit.ExecuteNonQueryAsync() != 1) return null;
        }
        if (tx != null) await tx.CommitAsync();
        return updated;
    }

    public async Task<InternetJobRecord?> AbortEditAsync(InternetJobRecord queued, bool expired) {
        var current = queued;
        while (current?.RestoreEdit(queued.Pending!.CommandId,expired) is { } restored) {
            var saved = await SaveAsync(restored,current.Pending,expired ? "expired" : "failed");
            if (saved != null) return saved;
            var latest = await GetAsync(queued.JobId,queued.OwnerId);
            if (latest?.Version == current.Version) return null;
            current = latest;
        }
        return null;
    }

    public async Task<EditOutcome?> OutcomeAsync(JobCommandRecord command) {
        await using var cmd = Command("""
            SELECT status,response::text,error FROM webutau_job_commands WHERE job_id=$1 AND command_id=$2
            """,command.JobId,command.CommandId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new(reader.GetString(0),reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<JsonElement?>(reader.GetString(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public async Task<bool> CanApplyAsync(JobCommandRecord command) {
        await using var cmd = Command("""
            SELECT 1 FROM webutau_job_commands WHERE job_id=$1 AND command_id=$2 AND status='pending'
                AND created_at + interval '60 seconds' > clock_timestamp() FOR UPDATE
            """,command.JobId,command.CommandId);
        return await cmd.ExecuteScalarAsync() != null;
    }

    public async Task<List<(InternetJobRecord Job,bool Expired)>> ReconcileAsync() {
        // 轮转扫描批次，避免活跃任务或队列限额长期挡住后面的记录。
        await using var cmd = source.CreateCommand("""
            WITH candidates AS (
                SELECT j.job_id, c.created_at <= now()-interval '60 seconds' AS expired
                FROM webutau_jobs j LEFT JOIN webutau_job_commands c ON c.job_id=j.job_id AND c.status='pending'
                WHERE j.expires_at>now() AND j.updated_at < now()-interval '20 seconds'
                    AND (j.snapshot->>'Status'='queued' OR c.command_id IS NOT NULL)
                ORDER BY j.updated_at LIMIT 100 FOR UPDATE OF j SKIP LOCKED
            )
            UPDATE webutau_jobs j SET updated_at=now() FROM candidates c WHERE j.job_id=c.job_id
            RETURNING j.snapshot::text,coalesce(c.expired,false)
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<(InternetJobRecord,bool)>();
        while (await reader.ReadAsync())
            rows.Add((JsonSerializer.Deserialize<InternetJobRecord>(reader.GetString(0))!,reader.GetBoolean(1)));
        return rows;
    }

    public async Task<List<JobCommandRecord>> CommandsAsync(InternetJobRecord job) {
        await using var cmd = Command("""
            SELECT revision,command_type,payload_json::text,command_id FROM webutau_job_commands
            JOIN webutau_jobs USING(job_id) WHERE job_id=$1 AND owner_id=$2 AND status='applied' ORDER BY revision
            """, job.JobId, job.OwnerId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<JobCommandRecord>();
        while (await reader.ReadAsync())
            rows.Add(new(job.JobId, reader.GetInt64(0), reader.GetString(1), JsonSerializer.Deserialize<JsonElement>(reader.GetString(2))) { CommandId = reader.GetGuid(3) });
        return rows;
    }

    public async Task<List<(string Id,string Owner)>> ExpiredAsync() {
        await using var cmd = source.CreateCommand("SELECT job_id,owner_id FROM webutau_jobs WHERE expires_at<=now() LIMIT 100");
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<(string,string)>();
        while (await reader.ReadAsync()) rows.Add((reader.GetString(0),reader.GetString(1)));
        return rows;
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
