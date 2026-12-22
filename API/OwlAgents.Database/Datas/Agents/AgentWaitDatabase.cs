using System.Data.Common;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Database.Datas.Agents;

// Acceso a owl.AgentWait / owl.AgentWaitMember / owl.AgentWaitEvent (mig. 117). Las escrituras y las
// lecturas que deciden transiciones reciben la DbTransaction del coordinador, que bloquea la fila de
// la espera (UPDLOCK) para que dos evaluadores -el worker y una peticion de resultado- no asignen el
// mismo EventId ni pisen el checkpoint de un miembro.
public sealed class AgentWaitDatabase
{
    // Proyeccion constante. NUNCA interpolar input de usuario: parametros (@id, @owner...).
    private const string WaitColumns =
        "WaitId, OwnerUserId, IdempotencyKey, RequestHash, Mode, PoolId, ClientKind, Status, LastEventId, " +
        "InactivitySeconds, CreatedAt, UpdatedAt, LastEvaluatedAt, ExpiresAt, CompletedAt, PurgeAfter";

    private const string MemberColumns =
        "WaitId, MemberId, Ordinal, InternalSessionId, TurnRef, AnchorSeq, LastObservedSeq, LastProgressSeq, " +
        "ProgressSeen, State, LastStatus, WaitingQuestionIds, Inactive, LastProgressAt, LastProgressEventAt, " +
        "ResolvedAt, UpdatedAt";

    private static AgentWaitRow MapWait(DbDataReader r) => new()
    {
        WaitId = r.GetString(0),
        OwnerUserId = r.GetString(1),
        IdempotencyKey = r.GetString(2),
        RequestHash = r.GetString(3),
        Mode = r.GetString(4),
        PoolId = r.IsDBNull(5) ? null : r.GetString(5),
        ClientKind = r.IsDBNull(6) ? null : r.GetString(6),
        Status = r.GetString(7),
        LastEventId = r.GetInt64(8),
        InactivitySeconds = r.GetInt32(9),
        CreatedAt = r.GetDateTime(10),
        UpdatedAt = r.GetDateTime(11),
        LastEvaluatedAt = r.IsDBNull(12) ? null : r.GetDateTime(12),
        ExpiresAt = r.GetDateTime(13),
        CompletedAt = r.IsDBNull(14) ? null : r.GetDateTime(14),
        PurgeAfter = r.IsDBNull(15) ? null : r.GetDateTime(15)
    };

    private static AgentWaitMemberRow MapMember(DbDataReader r) => new()
    {
        WaitId = r.GetString(0),
        MemberId = r.GetString(1),
        Ordinal = r.GetInt32(2),
        InternalSessionId = r.GetString(3),
        TurnRef = r.IsDBNull(4) ? null : r.GetString(4),
        AnchorSeq = r.GetInt64(5),
        LastObservedSeq = r.GetInt64(6),
        LastProgressSeq = r.IsDBNull(7) ? null : r.GetInt64(7),
        ProgressSeen = r.GetBoolean(8),
        State = r.GetString(9),
        LastStatus = r.IsDBNull(10) ? null : r.GetInt32(10),
        WaitingQuestionIds = r.IsDBNull(11) ? null : r.GetString(11),
        Inactive = r.GetBoolean(12),
        LastProgressAt = r.GetDateTime(13),
        LastProgressEventAt = r.IsDBNull(14) ? null : r.GetDateTime(14),
        ResolvedAt = r.IsDBNull(15) ? null : r.GetDateTime(15),
        UpdatedAt = r.GetDateTime(16)
    };

    public async Task<AgentWaitRow?> GetAsync(DbConnection conn, DbTransaction? tx, string waitId,
        bool lockRow, CancellationToken ct)
    {
        var hint = lockRow ? " WITH (UPDLOCK, ROWLOCK)" : "";
        await using var cmd = new AgentDbCommand($"SELECT {WaitColumns} FROM owl.AgentWait{hint} WHERE WaitId = @id;", conn, tx, postgresSql: $"""
            SELECT {WaitColumns} FROM owl.AgentWait WHERE WaitId=@id{(lockRow ? " FOR UPDATE" : "")};
            """);
        cmd.Parameters.AddWithValue("@id", waitId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? MapWait(r) : null;
    }

    // La clave es unica POR PROPIETARIO: otro owner con la misma clave no ve esta espera.
    public async Task<AgentWaitRow?> GetByIdempotencyKeyAsync(DbConnection conn, DbTransaction? tx,
        string ownerUserId, string idempotencyKey, CancellationToken ct)
    {
        await PostgresLocks.TransactionAsync(conn,tx,"wait:"+ownerUserId+":"+idempotencyKey,ct);

        await using var cmd = new AgentDbCommand(
            $"SELECT {WaitColumns} FROM owl.AgentWait WHERE OwnerUserId = @owner AND IdempotencyKey = @key;",
            conn, tx);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@key", idempotencyKey);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? MapWait(r) : null;
    }

    public async Task<int> CountOpenByOwnerAsync(DbConnection conn, DbTransaction? tx, string ownerUserId,
        CancellationToken ct)
    {
        await PostgresLocks.TransactionAsync(conn, tx, "wait-owner:" + ownerUserId, ct);

        await using var cmd = new AgentDbCommand(
            "SELECT COUNT(*) FROM owl.AgentWait WHERE OwnerUserId = @owner AND CompletedAt IS NULL;", conn, tx);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task InsertAsync(DbConnection conn, DbTransaction tx, AgentWaitRow wait,
        IReadOnlyList<AgentWaitMemberRow> members, CancellationToken ct)
    {
        await using (var cmd = new AgentDbCommand("""
            INSERT INTO owl.AgentWait
                (WaitId, OwnerUserId, IdempotencyKey, RequestHash, Mode, PoolId, ClientKind, Status,
                 LastEventId, InactivitySeconds, CreatedAt, UpdatedAt, LastEvaluatedAt, ExpiresAt,
                 CompletedAt, PurgeAfter)
            VALUES
                (@id, @owner, @key, @hash, @mode, @pool, @client, @status, @lastEvent, @inactivity,
                 @created, @updated, NULL, @expires, NULL, NULL);
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("@id", wait.WaitId);
            cmd.Parameters.AddWithValue("@owner", wait.OwnerUserId);
            cmd.Parameters.AddWithValue("@key", wait.IdempotencyKey);
            cmd.Parameters.AddWithValue("@hash", wait.RequestHash);
            cmd.Parameters.AddWithValue("@mode", wait.Mode);
            cmd.Parameters.AddWithValue("@pool", (object?)wait.PoolId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@client", (object?)wait.ClientKind ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@status", wait.Status);
            cmd.Parameters.AddWithValue("@lastEvent", wait.LastEventId);
            cmd.Parameters.AddWithValue("@inactivity", wait.InactivitySeconds);
            cmd.Parameters.AddWithValue("@created", wait.CreatedAt);
            cmd.Parameters.AddWithValue("@updated", wait.UpdatedAt);
            cmd.Parameters.AddWithValue("@expires", wait.ExpiresAt);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var member in members)
        {
            await using var cmd = new AgentDbCommand($"""
                INSERT INTO owl.AgentWaitMember ({MemberColumns})
                VALUES (@wait, @member, @ordinal, @session, @turnRef, @anchor, @observed, @progressSeq,
                        @progressSeen, @state, @lastStatus, @questions, @inactive, @progressAt,
                        @progressEventAt, @resolved, @updated);
                """, conn, tx);
            AddMemberParameters(cmd, member);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<List<AgentWaitMemberRow>> ListMembersAsync(DbConnection conn, DbTransaction? tx,
        string waitId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            $"SELECT {MemberColumns} FROM owl.AgentWaitMember WHERE WaitId = @id ORDER BY Ordinal, MemberId;",
            conn, tx);
        cmd.Parameters.AddWithValue("@id", waitId);
        var list = new List<AgentWaitMemberRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(MapMember(r));
        return list;
    }

    public async Task UpdateMemberAsync(DbConnection conn, DbTransaction tx, AgentWaitMemberRow member,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentWaitMember
               SET LastObservedSeq = @observed,
                   LastProgressSeq = @progressSeq,
                   ProgressSeen = @progressSeen,
                   State = @state,
                   LastStatus = @lastStatus,
                   WaitingQuestionIds = @questions,
                   Inactive = @inactive,
                   LastProgressAt = @progressAt,
                   LastProgressEventAt = @progressEventAt,
                   ResolvedAt = @resolved,
                   UpdatedAt = @updated
             WHERE WaitId = @wait AND MemberId = @member;
            """, conn, tx);
        AddMemberParameters(cmd, member);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpdateWaitAsync(DbConnection conn, DbTransaction tx, AgentWaitRow wait, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentWait
               SET Status = @status,
                   LastEventId = @lastEvent,
                   UpdatedAt = @updated,
                   LastEvaluatedAt = @evaluated,
                   CompletedAt = @completed,
                   PurgeAfter = @purge
             WHERE WaitId = @id;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", wait.WaitId);
        cmd.Parameters.AddWithValue("@status", wait.Status);
        cmd.Parameters.AddWithValue("@lastEvent", wait.LastEventId);
        cmd.Parameters.AddWithValue("@updated", wait.UpdatedAt);
        cmd.Parameters.AddWithValue("@evaluated", (object?)wait.LastEvaluatedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@completed", (object?)wait.CompletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@purge", (object?)wait.PurgeAfter ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Inserta el evento salvo que su DedupKey ya exista: reevaluar la misma transicion no la repite.
    // El EventId lo asigna el llamador bajo el bloqueo de la espera. Devuelve false en replays.
    public async Task<bool> InsertEventAsync(DbConnection conn, DbTransaction tx, AgentWaitEventRow evt,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            IF EXISTS (SELECT 1 FROM owl.AgentWaitEvent WHERE WaitId = @wait AND DedupKey = @dedup)
            BEGIN
                SELECT CAST(0 AS bit);
                RETURN;
            END;

            INSERT INTO owl.AgentWaitEvent
                (WaitId, EventId, MemberId, InternalSessionId, Type, SessionStatus, SourceSeq,
                 QuestionRequestId, Detail, DedupKey, CreatedAt)
            VALUES
                (@wait, @event, @member, @session, @type, @status, @sourceSeq, @question, @detail,
                 @dedup, @created);
            SELECT CAST(1 AS bit);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentWaitEvent(WaitId,EventId,MemberId,InternalSessionId,Type,SessionStatus,SourceSeq,QuestionRequestId,Detail,DedupKey,CreatedAt)
            VALUES(@wait,@event,@member,@session,@type,@status,@sourceSeq,@question,@detail,@dedup,@created)
            ON CONFLICT(WaitId,DedupKey) DO NOTHING RETURNING TRUE;
            """);
        cmd.Parameters.AddWithValue("@wait", evt.WaitId);
        cmd.Parameters.AddWithValue("@event", evt.EventId);
        cmd.Parameters.AddWithValue("@member", (object?)evt.MemberId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@session", (object?)evt.InternalSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@type", evt.Type);
        cmd.Parameters.AddWithValue("@status", (object?)evt.SessionStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sourceSeq", (object?)evt.SourceSeq ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@question", (object?)evt.QuestionRequestId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@detail", (object?)evt.Detail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@dedup", evt.DedupKey);
        cmd.Parameters.AddWithValue("@created", evt.CreatedAt);
        return Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct));
    }

    // Leer no consume: el mismo cursor devuelve el mismo rango hasta que el cliente avance.
    public async Task<List<AgentWaitEventRow>> ListEventsAsync(DbConnection conn, string waitId,
        long afterEventId, int max, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            SELECT TOP (@max) WaitId, EventId, MemberId, InternalSessionId, Type, SessionStatus, SourceSeq,
                   QuestionRequestId, Detail, DedupKey, CreatedAt
              FROM owl.AgentWaitEvent
             WHERE WaitId = @wait AND EventId > @after
             ORDER BY EventId ASC;
            """, """
            SELECT WaitId, EventId, MemberId, InternalSessionId, Type, SessionStatus, SourceSeq,
                   QuestionRequestId, Detail, DedupKey, CreatedAt
              FROM owl.AgentWaitEvent
             WHERE WaitId = @wait AND EventId > @after
             ORDER BY EventId ASC LIMIT @max;
            """), conn);
        cmd.Parameters.AddWithValue("@max", Math.Max(1, max));
        cmd.Parameters.AddWithValue("@wait", waitId);
        cmd.Parameters.AddWithValue("@after", afterEventId);
        var list = new List<AgentWaitEventRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new AgentWaitEventRow
            {
                WaitId = r.GetString(0),
                EventId = r.GetInt64(1),
                MemberId = r.IsDBNull(2) ? null : r.GetString(2),
                InternalSessionId = r.IsDBNull(3) ? null : r.GetString(3),
                Type = r.GetString(4),
                SessionStatus = r.IsDBNull(5) ? null : r.GetInt32(5),
                SourceSeq = r.IsDBNull(6) ? null : r.GetInt64(6),
                QuestionRequestId = r.IsDBNull(7) ? null : r.GetString(7),
                Detail = r.IsDBNull(8) ? null : r.GetString(8),
                DedupKey = r.GetString(9),
                CreatedAt = r.GetDateTime(10)
            });
        return list;
    }

    // Lote del coordinador: esperas abiertas, primero las que llevan mas tiempo sin evaluar (NULL antes).
    internal static string OpenWaitIdsSql(bool postgres) => postgres ? """
        SELECT WaitId
          FROM owl.AgentWait
         WHERE CompletedAt IS NULL
         ORDER BY LastEvaluatedAt ASC NULLS FIRST, WaitId ASC LIMIT @batch;
        """ : """
        SELECT TOP (@batch) WaitId
          FROM owl.AgentWait
         WHERE CompletedAt IS NULL
         ORDER BY LastEvaluatedAt ASC, WaitId ASC;
        """;

    public async Task<List<string>> ListOpenWaitIdsAsync(DbConnection conn, int batch, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(OpenWaitIdsSql(DbDialect.IsPostgres(conn)), conn);
        cmd.Parameters.AddWithValue("@batch", Math.Max(1, batch));
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
        return list;
    }

    // Retencion: borra esperas cerradas cuyo PurgeAfter ya paso (miembros y eventos caen en cascada).
    public async Task<int> PurgeAsync(DbConnection conn, DateTime now, int batch, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            DELETE TOP (@batch) FROM owl.AgentWait
             WHERE PurgeAfter IS NOT NULL AND PurgeAfter < @now;
            """, conn, null, postgresSql: """
            DELETE FROM owl.AgentWait WHERE WaitId IN (
             SELECT WaitId FROM owl.AgentWait WHERE PurgeAfter IS NOT NULL AND PurgeAfter<@now LIMIT @batch FOR UPDATE SKIP LOCKED
            );
            """);
        cmd.Parameters.AddWithValue("@batch", Math.Max(1, batch));
        cmd.Parameters.AddWithValue("@now", now);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    // Seq de la burbuja del turno. La tabla de dedup sobrevive a la poda del ring-buffer de salida.
    public async Task<long?> ResolveTurnSeqAsync(DbConnection conn, DbTransaction? tx, string internalSessionId,
        string turnRef, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT Seq FROM owl.AgentSessionOutputDedup
             WHERE InternalSessionId = @id AND SourceEventId = @ref;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        cmd.Parameters.AddWithValue("@ref", turnRef);
        return await cmd.ExecuteScalarAsync(ct) is long seq ? seq : null;
    }

    // Estado ANTES que la salida: si un Idle se lee primero, la salida leida despues ya incluye las
    // filas del final del turno (el proveedor las confirma antes de cambiar el estado).
    public async Task<AgentWaitSessionProbe?> ProbeSessionAsync(DbConnection conn, DbTransaction? tx,
        string internalSessionId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT OwnerUserId, Status, LastSeq FROM owl.AgentSession WHERE InternalSessionId = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new AgentWaitSessionProbe(r.GetString(0), r.GetInt32(1), r.GetInt64(2))
            : null;
    }

    // Maximo Seq leido y maximo Seq de progreso (cualquier stream salvo la burbuja 'user') posteriores
    // al checkpoint. Si la poda ya se llevo esas filas, la tabla de dedup conserva el Seq y el origen.
    public async Task<AgentWaitOutputProbe> ProbeOutputAsync(DbConnection conn, DbTransaction? tx,
        string internalSessionId, long afterSeq, long sessionLastSeq, CancellationToken ct)
    {
        AgentWaitOutputProbe live = new(null, null);
        await using (var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            SELECT MAX(Seq), MAX(CASE WHEN Stream <> N'user' THEN Seq END)
              FROM owl.AgentSessionOutput
             WHERE InternalSessionId = @id AND Seq > @after;
            """, """
            SELECT MAX(Seq), MAX(CASE WHEN Stream <> 'user' THEN Seq END)
              FROM owl.AgentSessionOutput
             WHERE InternalSessionId = @id AND Seq > @after;
            """), conn, tx))
        {
            cmd.Parameters.AddWithValue("@id", internalSessionId);
            cmd.Parameters.AddWithValue("@after", afterSeq);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct) && !r.IsDBNull(0))
                live = new AgentWaitOutputProbe(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1));
        }

        if (sessionLastSeq <= afterSeq || (live.ProgressSeq is not null && live.MaxSeq >= sessionLastSeq))
            return live;

        // A late registration/reconnect can see only recent user rows in the ring buffer
        // while the agent's completion was already pruned. Always merge the persisted
        // dedup checkpoint when the live slice does not conclusively contain progress.
        await using var pruned = new AgentDbCommand(DbDialect.Choose(conn, """
            SELECT MAX(Seq), MAX(CASE WHEN SourceEventId NOT LIKE N'user:%' THEN Seq END)
              FROM owl.AgentSessionOutputDedup
             WHERE InternalSessionId = @id AND Seq > @after AND Seq <= @last;
            """, """
            SELECT MAX(Seq), MAX(CASE WHEN SourceEventId NOT LIKE 'user:%' THEN Seq END)
              FROM owl.AgentSessionOutputDedup
             WHERE InternalSessionId = @id AND Seq > @after AND Seq <= @last;
            """), conn, tx);
        pruned.Parameters.AddWithValue("@id", internalSessionId);
        pruned.Parameters.AddWithValue("@after", afterSeq);
        pruned.Parameters.AddWithValue("@last", sessionLastSeq);
        await using var reader = await pruned.ExecuteReaderAsync(ct);
        var persisted = await reader.ReadAsync(ct) && !reader.IsDBNull(0)
            ? new AgentWaitOutputProbe(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1))
            : new AgentWaitOutputProbe(null, null);
        static long? Max(long? a, long? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
        return new AgentWaitOutputProbe(Max(live.MaxSeq, persisted.MaxSeq), Max(live.ProgressSeq, persisted.ProgressSeq));
    }

    private static void AddMemberParameters(AgentDbCommand cmd, AgentWaitMemberRow member)
    {
        cmd.Parameters.AddWithValue("@wait", member.WaitId);
        cmd.Parameters.AddWithValue("@member", member.MemberId);
        cmd.Parameters.AddWithValue("@ordinal", member.Ordinal);
        cmd.Parameters.AddWithValue("@session", member.InternalSessionId);
        cmd.Parameters.AddWithValue("@turnRef", (object?)member.TurnRef ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@anchor", member.AnchorSeq);
        cmd.Parameters.AddWithValue("@observed", member.LastObservedSeq);
        cmd.Parameters.AddWithValue("@progressSeq", (object?)member.LastProgressSeq ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@progressSeen", member.ProgressSeen);
        cmd.Parameters.AddWithValue("@state", member.State);
        cmd.Parameters.AddWithValue("@lastStatus", (object?)member.LastStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@questions", (object?)member.WaitingQuestionIds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@inactive", member.Inactive);
        cmd.Parameters.AddWithValue("@progressAt", member.LastProgressAt);
        cmd.Parameters.AddWithValue("@progressEventAt", (object?)member.LastProgressEventAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@resolved", (object?)member.ResolvedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updated", member.UpdatedAt);
    }
}

public sealed class AgentWaitRow
{
    public string WaitId { get; set; } = "";
    public string OwnerUserId { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string Mode { get; set; } = "single";
    public string? PoolId { get; set; }
    public string? ClientKind { get; set; }
    public string Status { get; set; } = "active";
    public long LastEventId { get; set; }
    public int InactivitySeconds { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastEvaluatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    // Cierre de la observacion (completed, expired o cancelled). NULL = abierta.
    public DateTime? CompletedAt { get; set; }
    public DateTime? PurgeAfter { get; set; }
}

public sealed class AgentWaitMemberRow
{
    public string WaitId { get; set; } = "";
    public string MemberId { get; set; } = "";
    public int Ordinal { get; set; }
    public string InternalSessionId { get; set; } = "";
    public string? TurnRef { get; set; }
    public long AnchorSeq { get; set; }
    public long LastObservedSeq { get; set; }
    public long? LastProgressSeq { get; set; }
    public bool ProgressSeen { get; set; }
    public string State { get; set; } = "pending";
    public int? LastStatus { get; set; }
    // Ids de pregunta nativa pendientes separados por coma (los ids son GUID "N").
    public string? WaitingQuestionIds { get; set; }
    public bool Inactive { get; set; }
    public DateTime LastProgressAt { get; set; }
    public DateTime? LastProgressEventAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public AgentWaitMemberRow Clone() => (AgentWaitMemberRow)MemberwiseClone();

    // Igualdad de checkpoint sin UpdatedAt: decide si hace falta escribir la fila.
    public bool SameCheckpoint(AgentWaitMemberRow other) =>
        LastObservedSeq == other.LastObservedSeq && LastProgressSeq == other.LastProgressSeq &&
        ProgressSeen == other.ProgressSeen && State == other.State && LastStatus == other.LastStatus &&
        WaitingQuestionIds == other.WaitingQuestionIds && Inactive == other.Inactive &&
        LastProgressAt == other.LastProgressAt && LastProgressEventAt == other.LastProgressEventAt &&
        ResolvedAt == other.ResolvedAt;
}

public sealed class AgentWaitEventRow
{
    public string WaitId { get; set; } = "";
    public long EventId { get; set; }
    public string? MemberId { get; set; }
    public string? InternalSessionId { get; set; }
    public string Type { get; set; } = "";
    public int? SessionStatus { get; set; }
    public long? SourceSeq { get; set; }
    public string? QuestionRequestId { get; set; }
    public string? Detail { get; set; }
    public string DedupKey { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed record AgentWaitSessionProbe(string OwnerUserId, int Status, long LastSeq);

public sealed record AgentWaitOutputProbe(long? MaxSeq, long? ProgressSeq);
