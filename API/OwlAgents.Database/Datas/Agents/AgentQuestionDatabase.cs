using System.Data.Common;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Database.Datas.Agents;

/// <summary>
/// Persistencia de preguntas nativas. La respuesta secreta no se guarda: solo el hash de
/// idempotencia. El callback del CLI no se reconstruye desde esta tabla.
/// </summary>
public sealed class AgentQuestionDatabase
{
    public async Task UpsertAsync(DbConnection conn, DbTransaction tx, AgentQuestionRow row, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            MERGE owl.AgentQuestion AS target
            USING (
                SELECT s.InternalSessionId, s.OwnerUserId
                FROM owl.AgentSession s
                WHERE s.InternalSessionId = @session
            ) AS source
            ON target.QuestionRequestId = @id
            WHEN MATCHED THEN UPDATE SET
                State = @state,
                Replayable = @replayable,
                HasSecret = @secret,
                SchemaJson = @schema,
                AnswerJson = @answer,
                AnswerHash = @hash,
                IdempotencyKey = @idem,
                ResolvedAt = @resolved,
                Resolution = @resolution,
                TimeoutMs = @timeout
            WHEN NOT MATCHED THEN INSERT (
                QuestionRequestId, InternalSessionId, OwnerUserId, Provider, CorrelationId, Method,
                ThreadId, TurnId, ItemId, ToolUseId, State, Replayable, HasSecret, SchemaJson,
                AnswerJson, AnswerHash, IdempotencyKey, CreatedAt, ResolvedAt, Resolution, TimeoutMs)
            VALUES (
                @id, source.InternalSessionId, source.OwnerUserId, @provider, @correlation, @method,
                @thread, @turn, @item, @tool, @state, @replayable, @secret, @schema,
                @answer, @hash, @idem, @created, @resolved, @resolution, @timeout);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentQuestion(QuestionRequestId,InternalSessionId,OwnerUserId,Provider,CorrelationId,Method,ThreadId,TurnId,ItemId,ToolUseId,
            State,Replayable,HasSecret,SchemaJson,AnswerJson,AnswerHash,IdempotencyKey,CreatedAt,ResolvedAt,Resolution,TimeoutMs)
            SELECT @id,s.InternalSessionId,s.OwnerUserId,@provider,@correlation,@method,@thread,@turn,@item,@tool,@state,@replayable,@secret,
            @schema,@answer,@hash,@idem,@created,@resolved,@resolution,@timeout FROM owl.AgentSession s WHERE s.InternalSessionId=@session
            ON CONFLICT(QuestionRequestId) DO UPDATE SET State=EXCLUDED.State,Replayable=EXCLUDED.Replayable,HasSecret=EXCLUDED.HasSecret,
            SchemaJson=EXCLUDED.SchemaJson,AnswerJson=EXCLUDED.AnswerJson,AnswerHash=EXCLUDED.AnswerHash,IdempotencyKey=EXCLUDED.IdempotencyKey,
            ResolvedAt=EXCLUDED.ResolvedAt,Resolution=EXCLUDED.Resolution,TimeoutMs=EXCLUDED.TimeoutMs;
            """);
        cmd.Parameters.AddWithValue("@id", row.QuestionRequestId);
        cmd.Parameters.AddWithValue("@session", row.InternalSessionId);
        cmd.Parameters.AddWithValue("@provider", row.Provider);
        cmd.Parameters.AddWithValue("@correlation", row.CorrelationId);
        cmd.Parameters.AddWithValue("@method", (object?)row.Method ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@thread", (object?)row.ThreadId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@turn", (object?)row.TurnId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@item", (object?)row.ItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tool", (object?)row.ToolUseId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@state", row.State);
        cmd.Parameters.AddWithValue("@replayable", row.Replayable);
        cmd.Parameters.AddWithValue("@secret", row.HasSecret);
        cmd.Parameters.AddWithValue("@schema", row.SchemaJson);
        cmd.Parameters.AddWithValue("@answer", (object?)row.AnswerJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@hash", (object?)row.AnswerHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@idem", (object?)row.IdempotencyKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created", row.CreatedAt);
        cmd.Parameters.AddWithValue("@resolved", (object?)row.ResolvedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@resolution", (object?)row.Resolution ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@timeout", (object?)row.TimeoutMs ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> MarkPendingLostAsync(DbConnection conn, DbTransaction tx, string internalSessionId,
        string resolution, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            UPDATE owl.AgentQuestion
            SET State = N'provider_lost', Replayable = 0, ResolvedAt = SYSUTCDATETIME(), Resolution = @resolution
            WHERE InternalSessionId = @session AND State = N'pending';
            """, """
            UPDATE owl.AgentQuestion
            SET State = 'provider_lost', Replayable=FALSE, ResolvedAt = CURRENT_TIMESTAMP, Resolution = @resolution
            WHERE InternalSessionId = @session AND State = 'pending';
            """), conn, tx);
        cmd.Parameters.AddWithValue("@session", internalSessionId);
        cmd.Parameters.AddWithValue("@resolution", resolution);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed class AgentQuestionRow
{
    public string QuestionRequestId { get; init; } = "";
    public string InternalSessionId { get; init; } = "";
    public string Provider { get; init; } = "";
    public string CorrelationId { get; init; } = "";
    public string? Method { get; init; }
    public string? ThreadId { get; init; }
    public string? TurnId { get; init; }
    public string? ItemId { get; init; }
    public string? ToolUseId { get; init; }
    public string State { get; init; } = "pending";
    public bool Replayable { get; init; } = true;
    public bool HasSecret { get; init; }
    public string SchemaJson { get; init; } = "[]";
    public string? AnswerJson { get; init; }
    public string? AnswerHash { get; init; }
    public string? IdempotencyKey { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? ResolvedAt { get; init; }
    public string? Resolution { get; init; }
    public int? TimeoutMs { get; init; }
}
