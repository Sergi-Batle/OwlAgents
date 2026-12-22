using System.Data.Common;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Database.Datas.Agents;

public sealed partial class AgentSessionDatabase
{
    private const string PgSummaryBaseColumns =
        "InternalSessionId, MachineId, OwnerUserId, IdempotencyKey, ExternalSessionId, Provider, Repo, " +
        "Worktree, CAST('' AS text) AS Prompt, Status, StatusReason, LastSeq, CreatedAt, StartedAt, EndedAt, " +
        "LlmTypeID, PromptID, Thinking, ExternalRefType, ExternalRefId, CAST(NULL AS text) AS Metadata, Title, WorkspaceId";
    private const string PgMissingGroupColumns = "NULL::integer AS AgentsGroupID,NULL::text AS ParentInternalSessionId,NULL::text AS AgentRole,NULL::text AS AgentCapabilities";
    private const string PgMissingTodoColumns = "NULL::bigint AS TodoVersion,NULL::integer AS TodoTotal,NULL::integer AS TodoPending,NULL::integer AS TodoInProgress,NULL::integer AS TodoCompleted,NULL::text AS TodoActiveText,NULL::boolean AS TodoIsPartial";
    private static string PostgresColumns(bool groups, bool summary)
        => (summary ? PgSummaryBaseColumns : SessionBaseColumns) + ", " + (groups ? GroupColumns : PgMissingGroupColumns);

    private static async Task<bool> AppendPostgresOutputAsync(DbConnection conn, DbTransaction tx,
        string internalId, string sourceEventId, string stream, string? chunk, DateTime ts, CancellationToken ct,
        string? messageId, string phase, string? title, string? detail)
    {
        await using var rowLock = new AgentDbCommand("SELECT LastSeq FROM owl.AgentSession WHERE InternalSessionId=@id FOR UPDATE;", conn, tx);
        rowLock.Parameters.AddWithValue("@id", internalId);
        var current = await rowLock.ExecuteScalarAsync(ct);
        if (current is null or DBNull) throw new InvalidOperationException("La sesion de agente no existe.");
        await using var cmd = new AgentDbCommand("""
            WITH dedup AS (
                INSERT INTO owl.AgentSessionOutputDedup(InternalSessionId,SourceEventId,Seq)
                VALUES(@id,@event,@seq) ON CONFLICT(InternalSessionId,SourceEventId) DO NOTHING RETURNING Seq
            ), output AS (
                INSERT INTO owl.AgentSessionOutput(InternalSessionId,Seq,SourceEventId,Stream,Chunk,Ts,MessageId,Phase,Title,Detail)
                SELECT @id,Seq,@event,@stream,@chunk,@ts,@messageId,@phase,@title,@detail FROM dedup RETURNING Seq
            ), changed AS (
                UPDATE owl.AgentSession SET LastSeq=@seq WHERE InternalSessionId=@id AND EXISTS(SELECT 1 FROM output) RETURNING 1
            ) SELECT EXISTS(SELECT 1 FROM changed);
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@event", sourceEventId);
        cmd.Parameters.AddWithValue("@seq", Convert.ToInt64(current) + 1);
        cmd.Parameters.AddWithValue("@stream", stream);
        cmd.Parameters.AddWithValue("@chunk", chunk ?? "");
        cmd.Parameters.AddWithValue("@ts", ts);
        cmd.Parameters.AddWithValue("@messageId", messageId);
        cmd.Parameters.AddWithValue("@phase", string.IsNullOrWhiteSpace(phase) ? "final" : phase.Trim());
        cmd.Parameters.AddWithValue("@title", title);
        cmd.Parameters.AddWithValue("@detail", detail);
        return Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct));
    }
}
