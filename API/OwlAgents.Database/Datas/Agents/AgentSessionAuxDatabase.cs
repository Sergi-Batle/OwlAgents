using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

/// <summary>Persistencia append-only de usage, adjuntos, cola de input y compactacion.</summary>
public sealed partial class AgentSessionAuxDatabase
{
    private static SessionUsageData MapUsage(DbDataReader r) => new()
    {
        UsageId = r.GetInt64(0), InternalSessionId = r.GetString(1), ProviderTurnId = r.IsDBNull(2) ? null : r.GetString(2),
        Kind = r.GetString(3), InputTokens = r.IsDBNull(4) ? null : r.GetInt64(4), OutputTokens = r.IsDBNull(5) ? null : r.GetInt64(5),
        CacheReadTokens = r.IsDBNull(6) ? null : r.GetInt64(6), CacheWriteTokens = r.IsDBNull(7) ? null : r.GetInt64(7),
        ContextUsedTokens = r.IsDBNull(8) ? null : r.GetInt64(8), ContextWindowTokens = r.IsDBNull(9) ? null : r.GetInt64(9),
        ContextPercent = r.IsDBNull(10) ? null : r.GetDecimal(10), CostUsd = r.IsDBNull(11) ? null : r.GetDecimal(11),
        Purpose = r.IsDBNull(12) ? null : r.GetString(12), RecordedAt = r.GetDateTime(13),
        CounterKind = r.GetString(14), Source = r.IsDBNull(15) ? null : r.GetString(15),
        ObservedAt = r.IsDBNull(16) ? null : DateTime.SpecifyKind(r.GetDateTime(16), DateTimeKind.Utc),
        EventId = r.IsDBNull(17) ? null : r.GetString(17), TotalTokens = r.IsDBNull(18) ? null : r.GetInt64(18),
        ContextKind = r.IsDBNull(19) ? null : r.GetString(19),
        CostCounterKind = r.IsDBNull(20) ? null : r.GetString(20)
    };

    public async Task<SessionUsageData> InsertUsageAsync(DbConnection conn, DbTransaction tx, SessionUsageData data, CancellationToken ct)
    {
        if (DbDialect.IsPostgres(conn))
        {
            await PostgresLocks.TransactionAsync(conn, tx, "usage:" + data.InternalSessionId, ct);
            if (data.EventId is not null)
            {
                await using var replay = new AgentDbCommand("SELECT UsageId,RecordedAt FROM owl.AgentSessionUsage WHERE InternalSessionId=@session AND Source IS NOT DISTINCT FROM @source::text AND EventId=@event;", conn, tx);
                replay.Parameters.AddWithValue("@session", data.InternalSessionId);
                replay.Parameters.AddWithValue("@source", data.Source);
                replay.Parameters.AddWithValue("@event", data.EventId);
                await using var existing = await replay.ExecuteReaderAsync(ct);
                if (await existing.ReadAsync(ct))
                { data.UsageId=existing.GetInt64(0); data.RecordedAt=existing.GetDateTime(1); data.IsReplay=true; return data; }
            }
        }

        await using var cmd = new AgentDbCommand("""
            IF @event IS NOT NULL AND EXISTS (
                SELECT 1 FROM owl.AgentSessionUsage WITH (UPDLOCK,HOLDLOCK)
                WHERE InternalSessionId=@session AND Source=@source AND EventId=@event)
                SELECT UsageId,RecordedAt,CAST(1 AS bit) FROM owl.AgentSessionUsage
                WHERE InternalSessionId=@session AND Source=@source AND EventId=@event;
            ELSE
                INSERT owl.AgentSessionUsage (InternalSessionId,ProviderTurnId,Kind,InputTokens,OutputTokens,CacheReadTokens,CacheWriteTokens,ContextUsedTokens,ContextWindowTokens,ContextPercent,CostUsd,Purpose,RecordedAt,CounterKind,Source,ObservedAt,EventId,TotalTokens,ContextKind,CostCounterKind)
                OUTPUT INSERTED.UsageId, INSERTED.RecordedAt, CAST(0 AS bit)
                VALUES (@session,@turn,@kind,@input,@output,@cacheRead,@cacheWrite,@contextUsed,@contextWindow,@percent,@cost,@purpose,@at,@counter,@source,@observed,@event,@total,@contextKind,@costCounter);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentSessionUsage(InternalSessionId,ProviderTurnId,Kind,InputTokens,OutputTokens,CacheReadTokens,CacheWriteTokens,ContextUsedTokens,ContextWindowTokens,ContextPercent,CostUsd,Purpose,RecordedAt,CounterKind,Source,ObservedAt,EventId,TotalTokens,ContextKind,CostCounterKind)
            VALUES(@session,@turn,@kind,@input,@output,@cacheRead,@cacheWrite,@contextUsed,@contextWindow,@percent,@cost,@purpose,@at,@counter,@source,@observed,@event,@total,@contextKind,@costCounter) RETURNING UsageId,RecordedAt,FALSE;
            """);
        cmd.Parameters.AddWithValue("@session", data.InternalSessionId); cmd.Parameters.AddWithValue("@turn", (object?)data.ProviderTurnId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@kind", data.Kind); cmd.Parameters.AddWithValue("@input", (object?)data.InputTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@output", (object?)data.OutputTokens ?? DBNull.Value); cmd.Parameters.AddWithValue("@cacheRead", (object?)data.CacheReadTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cacheWrite", (object?)data.CacheWriteTokens ?? DBNull.Value); cmd.Parameters.AddWithValue("@contextUsed", (object?)data.ContextUsedTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@contextWindow", (object?)data.ContextWindowTokens ?? DBNull.Value); cmd.Parameters.AddWithValue("@percent", (object?)data.ContextPercent ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cost", (object?)data.CostUsd ?? DBNull.Value); cmd.Parameters.AddWithValue("@purpose", (object?)data.Purpose ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@at", data.RecordedAt == default ? DateTime.UtcNow : data.RecordedAt);
        cmd.Parameters.AddWithValue("@counter", data.CounterKind);
        cmd.Parameters.AddWithValue("@source", (object?)data.Source ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@observed", (object?)data.ObservedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@event", (object?)data.EventId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@total", (object?)data.TotalTokens ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@contextKind", (object?)data.ContextKind ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@costCounter", (object?)data.CostCounterKind ?? DBNull.Value);
        await using var r = await cmd.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
        data.UsageId = r.GetInt64(0); data.RecordedAt = r.GetDateTime(1); data.IsReplay = r.GetBoolean(2); return data;
    }

    public async Task<List<SessionUsageData>> ListUsageAsync(DbConnection conn, string sessionId, long afterId, int limit, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, $"""
            SELECT TOP (@limit) {UsageColumns}
            FROM owl.AgentSessionUsage WHERE InternalSessionId=@session AND UsageId>@after ORDER BY UsageId;
            """, $"""
            SELECT {UsageColumns}
            FROM owl.AgentSessionUsage WHERE InternalSessionId=@session AND UsageId>@after ORDER BY UsageId LIMIT @limit;
            """), conn);
        cmd.Parameters.AddWithValue("@session", sessionId); cmd.Parameters.AddWithValue("@after", afterId); cmd.Parameters.AddWithValue("@limit", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct); var result = new List<SessionUsageData>(); while (await r.ReadAsync(ct)) result.Add(MapUsage(r)); return result;
    }

    public async Task<SessionUsageData?> GetUsageSummaryAsync(DbConnection conn, string sessionId, CancellationToken ct)
    {
        var summaries = await GetUsageSummariesAsync(conn, [sessionId], ct);
        return summaries.GetValueOrDefault(sessionId);
    }

    public async Task InsertAttachmentAsync(DbConnection conn, DbTransaction tx, AgentSessionAttachmentData attachment, byte[] content, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            INSERT owl.AgentSessionAttachment (AttachmentId,InternalSessionId,Name,MimeType,Content,Length,CreatedAt)
            SELECT @id,@session,@name,@mime,@content,@length,@created
            WHERE NOT EXISTS (SELECT 1 FROM owl.AgentSessionAttachment WHERE AttachmentId=@id);
            """, """
            INSERT INTO owl.AgentSessionAttachment (AttachmentId,InternalSessionId,Name,MimeType,Content,Length,CreatedAt)
            SELECT @id,@session,@name,@mime,@content,@length,@created
            WHERE NOT EXISTS (SELECT 1 FROM owl.AgentSessionAttachment WHERE AttachmentId=@id);
            """), conn, tx);
        cmd.Parameters.AddWithValue("@id", attachment.AttachmentId); cmd.Parameters.AddWithValue("@session", attachment.InternalSessionId); cmd.Parameters.AddWithValue("@name", attachment.Name);
        cmd.Parameters.AddWithValue("@mime", attachment.MimeType); cmd.Parameters.AddWithValue("@content", content); cmd.Parameters.AddWithValue("@length", attachment.Length); cmd.Parameters.AddWithValue("@created", attachment.CreatedAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<(AgentSessionAttachmentData Data, byte[] Content)?> GetAttachmentAsync(DbConnection conn, string sessionId, string attachmentId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT AttachmentId,InternalSessionId,Name,MimeType,Content,Length,CreatedAt FROM owl.AgentSessionAttachment
            WHERE InternalSessionId=@session AND AttachmentId=@id;
            """, conn); cmd.Parameters.AddWithValue("@session", sessionId); cmd.Parameters.AddWithValue("@id", attachmentId);
        await using var r = await cmd.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) return null;
        return (new AgentSessionAttachmentData { AttachmentId=r.GetString(0), InternalSessionId=r.GetString(1), Name=r.GetString(2), MimeType=r.GetString(3), Length=r.GetInt64(5), CreatedAt=r.GetDateTime(6) }, (byte[])r[4]);
    }

    public async Task<bool> EnqueueInputAsync(DbConnection conn, DbTransaction tx, string sessionId, string idempotencyKey, string kind, string inputJson, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            INSERT INTO owl.AgentSessionInputQueue (InternalSessionId,IdempotencyKey,Kind,InputJson)
            SELECT @session,@key,@kind,@input WHERE NOT EXISTS (SELECT 1 FROM owl.AgentSessionInputQueue WHERE InternalSessionId=@session AND IdempotencyKey=@key);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentSessionInputQueue(InternalSessionId,IdempotencyKey,Kind,InputJson) VALUES(@session,@key,@kind,@input) ON CONFLICT(InternalSessionId,IdempotencyKey) DO NOTHING;
            """); cmd.Parameters.AddWithValue("@session", sessionId); cmd.Parameters.AddWithValue("@key", idempotencyKey); cmd.Parameters.AddWithValue("@kind", kind); cmd.Parameters.AddWithValue("@input", inputJson);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<QueuedAgentInputData?> ClaimNextInputAsync(DbConnection conn, DbTransaction tx,
        string sessionId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            DECLARE @queueId bigint;
            SELECT TOP (1) @queueId=QueueId
            FROM owl.AgentSessionInputQueue WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE InternalSessionId=@session AND Status=N'pending'
            ORDER BY QueueId;

            IF @queueId IS NOT NULL
            BEGIN
                UPDATE owl.AgentSessionInputQueue
                SET Status=N'dispatching'
                OUTPUT INSERTED.QueueId,INSERTED.InternalSessionId,INSERTED.IdempotencyKey,
                       INSERTED.Kind,INSERTED.InputJson
                WHERE QueueId=@queueId;
            END
            """, conn, tx, postgresSql: """
            WITH next AS (SELECT QueueId FROM owl.AgentSessionInputQueue WHERE InternalSessionId=@session AND Status='pending' ORDER BY QueueId LIMIT 1 FOR UPDATE SKIP LOCKED) UPDATE owl.AgentSessionInputQueue q SET Status='dispatching' FROM next WHERE q.QueueId=next.QueueId RETURNING q.QueueId,q.InternalSessionId,q.IdempotencyKey,q.Kind,q.InputJson;
            """);
        cmd.Parameters.AddWithValue("@session", sessionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new QueuedAgentInputData
        {
            QueueId = r.GetInt64(0),
            InternalSessionId = r.GetString(1),
            IdempotencyKey = r.GetString(2),
            Kind = r.GetString(3),
            InputJson = r.GetString(4)
        };
    }

    public async Task SetInputQueueStatusAsync(DbConnection conn, DbTransaction tx, long queueId,
        string status, DateTime? dispatchedAt, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSessionInputQueue
            SET Status=@status,DispatchedAt=@dispatched
            WHERE QueueId=@id;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", queueId);
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@dispatched", (object?)dispatchedAt ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<SessionCompactionData?> GetCompactionByKeyAsync(DbConnection conn, string sessionId, string idempotencyKey, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("SELECT OperationId,InternalSessionId,Status,Reason,CreatedAt,CompletedAt FROM owl.AgentSessionCompaction WHERE InternalSessionId=@session AND IdempotencyKey=@key", conn);
        cmd.Parameters.AddWithValue("@session", sessionId); cmd.Parameters.AddWithValue("@key", idempotencyKey); await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new SessionCompactionData { OperationId=r.GetString(0), InternalSessionId=r.GetString(1), Status=r.GetString(2), Reason=r.IsDBNull(3)?null:r.GetString(3), CreatedAt=r.GetDateTime(4), CompletedAt=r.IsDBNull(5)?null:r.GetDateTime(5) } : null;
    }

    public async Task<SessionCompactionData?> GetActiveCompactionAsync(DbConnection conn,
        string sessionId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            SELECT TOP (1) OperationId,InternalSessionId,Status,Reason,CreatedAt,CompletedAt
            FROM owl.AgentSessionCompaction
            WHERE InternalSessionId=@session AND Status=N'started'
            ORDER BY CreatedAt DESC;
            """, """
            SELECT OperationId,InternalSessionId,Status,Reason,CreatedAt,CompletedAt
            FROM owl.AgentSessionCompaction
            WHERE InternalSessionId=@session AND Status='started'
            ORDER BY CreatedAt DESC LIMIT 1;
            """), conn);
        cmd.Parameters.AddWithValue("@session", sessionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new SessionCompactionData
        {
            OperationId = r.GetString(0), InternalSessionId = r.GetString(1), Status = r.GetString(2),
            Reason = r.IsDBNull(3) ? null : r.GetString(3), CreatedAt = r.GetDateTime(4),
            CompletedAt = r.IsDBNull(5) ? null : r.GetDateTime(5)
        } : null;
    }

    public async Task InsertCompactionAsync(DbConnection conn, DbTransaction tx, SessionCompactionData data, string idempotencyKey, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, "INSERT owl.AgentSessionCompaction(OperationId,InternalSessionId,IdempotencyKey,Status,Reason,CreatedAt,CompletedAt) VALUES(@id,@session,@key,@status,@reason,@created,@completed)", "INSERT INTO owl.AgentSessionCompaction(OperationId,InternalSessionId,IdempotencyKey,Status,Reason,CreatedAt,CompletedAt) VALUES(@id,@session,@key,@status,@reason,@created,@completed)"), conn, tx);
        cmd.Parameters.AddWithValue("@id", data.OperationId); cmd.Parameters.AddWithValue("@session", data.InternalSessionId); cmd.Parameters.AddWithValue("@key", idempotencyKey); cmd.Parameters.AddWithValue("@status", data.Status); cmd.Parameters.AddWithValue("@reason", (object?)data.Reason??DBNull.Value); cmd.Parameters.AddWithValue("@created", data.CreatedAt); cmd.Parameters.AddWithValue("@completed", (object?)data.CompletedAt??DBNull.Value); await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateCompactionAsync(DbConnection conn, DbTransaction tx, SessionCompactionData data, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("UPDATE owl.AgentSessionCompaction SET Status=@status,Reason=@reason,CompletedAt=@completed WHERE OperationId=@id AND InternalSessionId=@session", conn, tx);
        cmd.Parameters.AddWithValue("@id", data.OperationId); cmd.Parameters.AddWithValue("@session", data.InternalSessionId); cmd.Parameters.AddWithValue("@status", data.Status); cmd.Parameters.AddWithValue("@reason", (object?)data.Reason??DBNull.Value); cmd.Parameters.AddWithValue("@completed", (object?)data.CompletedAt??DBNull.Value); await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed class QueuedAgentInputData
{
    public long QueueId { get; set; }
    public string InternalSessionId { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string Kind { get; set; } = "followup";
    public string InputJson { get; set; } = "[]";
}
