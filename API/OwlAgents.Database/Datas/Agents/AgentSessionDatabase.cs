using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;

namespace OwlAgents.Database.Datas.Agents;

// Acceso a owl.AgentSession (+ owl.AgentSessionOutput). Status se persiste como int (SessionStatus).
// Las escrituras reciben la DbTransaction abierta por AgentSessionBusiness.
public sealed partial class AgentSessionDatabase
{
    // Listas de proyeccion constantes. Interpolar SOLO constantes como estas (SELECT {SessionColumns});
    // NUNCA interpolar input de usuario en SQL: usar parametros (@id, @owner...).
    private const string SessionBaseColumns =
        "InternalSessionId, MachineId, OwnerUserId, IdempotencyKey, ExternalSessionId, Provider, Repo, " +
        "Worktree, Prompt, Status, StatusReason, LastSeq, CreatedAt, StartedAt, EndedAt, " +
        "LlmTypeID, PromptID, Thinking, ExternalRefType, ExternalRefId, Metadata, Title, WorkspaceId";

    // Light paged listing keeps field order/types, but does not read megabyte-sized prompt
    // or metadata from SQL Server. Call an individual session tool for full details.
    private const string SessionSummaryBaseColumns =
        "InternalSessionId, MachineId, OwnerUserId, IdempotencyKey, ExternalSessionId, Provider, Repo, " +
        "Worktree, CAST(N'' AS NVARCHAR(MAX)) AS Prompt, Status, StatusReason, LastSeq, CreatedAt, StartedAt, EndedAt, " +
        "LlmTypeID, PromptID, Thinking, ExternalRefType, ExternalRefId, " +
        "CAST(NULL AS NVARCHAR(MAX)) AS Metadata, Title, WorkspaceId";

    // Columnas de la mig. 118. Sin ella se proyectan NULL con el mismo tipo y orden: Map no cambia y
    // la API sigue leyendo sesiones aunque se publique antes que la migracion (AgentGroupSchema).
    private const string GroupColumns = "AgentsGroupID, ParentInternalSessionId, AgentRole, AgentCapabilities";
    private const string MissingGroupColumns =
        "CAST(NULL AS INT) AS AgentsGroupID, CAST(NULL AS NVARCHAR(50)) AS ParentInternalSessionId, " +
        "CAST(NULL AS NVARCHAR(100)) AS AgentRole, CAST(NULL AS NVARCHAR(1000)) AS AgentCapabilities";

    private static string SessionColumns(bool groups)
        => SessionBaseColumns + ", " + (groups ? GroupColumns : MissingGroupColumns);

    private static string SessionSummaryColumns(bool groups)
        => SessionSummaryBaseColumns + ", " + (groups ? GroupColumns : MissingGroupColumns);

    // Mig. 119. Sin la tabla se proyectan NULL: Map deja TodoSummary a null y el listado no falla.
    private const string TodoColumns =
        "TodoVersion, TodoTotal, TodoPending, TodoInProgress, TodoCompleted, TodoActiveText, TodoIsPartial";
    private const string MissingTodoColumns =
        "CAST(NULL AS BIGINT) AS TodoVersion, CAST(NULL AS INT) AS TodoTotal, CAST(NULL AS INT) AS TodoPending, " +
        "CAST(NULL AS INT) AS TodoInProgress, CAST(NULL AS INT) AS TodoCompleted, " +
        "CAST(NULL AS NVARCHAR(200)) AS TodoActiveText, CAST(NULL AS BIT) AS TodoIsPartial";
    private const string TodoApply =
        " OUTER APPLY (SELECT TOP 1 t.Version AS TodoVersion, t.Total AS TodoTotal, t.Pending AS TodoPending, " +
        "t.InProgress AS TodoInProgress, t.Completed AS TodoCompleted, t.ActiveText AS TodoActiveText, " +
        "t.IsPartial AS TodoIsPartial FROM owl.AgentSessionTodo t " +
        "WHERE t.InternalSessionId = owl.AgentSession.InternalSessionId) todo";

    internal static string SelectSql(bool groups, bool summary, bool todos, string where)
        => $"SELECT {SessionProjection(groups, summary, todos)} FROM {SessionFrom(todos)}{where}";

    private static string SessionProjection(bool groups, bool summary, bool todos)
        => (summary ? SessionSummaryColumns(groups) : SessionColumns(groups)) +
           ", " + (todos ? TodoColumns : MissingTodoColumns);

    private static string SessionFrom(bool todos)
        => todos ? "owl.AgentSession" + TodoApply : "owl.AgentSession";

    private static async Task<(string SqlColumns, string From)> TodoProjectionAsync(
        DbConnection conn, DbTransaction? tx, bool groups, bool summary, CancellationToken ct)
    {
        var todos = await AgentTodoSchema.IsAvailableAsync(conn, tx, ct);
        if (DbDialect.IsPostgres(conn))
            return (PostgresColumns(groups, summary) + ", " + (todos ? TodoColumns : PgMissingTodoColumns),
                todos ? "owl.AgentSession LEFT JOIN LATERAL (SELECT t.Version AS TodoVersion, t.Total AS TodoTotal, t.Pending AS TodoPending, t.InProgress AS TodoInProgress, t.Completed AS TodoCompleted, t.ActiveText AS TodoActiveText, t.IsPartial AS TodoIsPartial FROM owl.AgentSessionTodo t WHERE t.InternalSessionId=owl.AgentSession.InternalSessionId LIMIT 1) todo ON TRUE" : "owl.AgentSession");
        return (SessionProjection(groups, summary, todos), SessionFrom(todos));
    }

    private static readonly int[] TerminalStatuses =
        [(int)SessionStatus.Completed, (int)SessionStatus.Stopped, (int)SessionStatus.Failed];

    // Tope del roster de un grupo: un grupo es un equipo, no un historico. Lo que pase de aqui se
    // informa como truncado.
    public const int MaxGroupRoster = 500;

    private static AgentSessionData Map(DbDataReader r) => new()
    {
        InternalSessionId = r.GetString(0),
        MachineId = r.GetString(1),
        OwnerUserId = r.GetString(2),
        IdempotencyKey = r.GetString(3),
        ExternalSessionId = r.IsDBNull(4) ? null : r.GetString(4),
        Provider = r.GetString(5),
        Repo = r.GetString(6),
        Worktree = r.IsDBNull(7) ? null : r.GetString(7),
        Prompt = r.GetString(8),
        Status = (SessionStatus)r.GetInt32(9),
        StatusReason = r.IsDBNull(10) ? null : r.GetString(10),
        LastSeq = r.GetInt64(11),
        CreatedAt = r.GetDateTime(12),
        StartedAt = r.IsDBNull(13) ? null : r.GetDateTime(13),
        EndedAt = r.IsDBNull(14) ? null : r.GetDateTime(14),
        LlmTypeID = r.IsDBNull(15) ? null : r.GetInt32(15),
        PromptID = r.IsDBNull(16) ? null : r.GetInt32(16),
        Thinking = r.IsDBNull(17) ? null : r.GetString(17),
        ExternalRefType = r.IsDBNull(18) ? null : r.GetString(18),
        ExternalRefId = r.IsDBNull(19) ? null : r.GetString(19),
        Metadata = r.IsDBNull(20) ? null : r.GetString(20),
        Title = r.IsDBNull(21) ? null : r.GetString(21),
        WorkspaceId = r.IsDBNull(22) ? null : r.GetString(22),
        AgentsGroupID = r.IsDBNull(23) ? null : r.GetInt32(23),
        ParentInternalSessionId = r.IsDBNull(24) ? null : r.GetString(24),
        AgentRole = r.IsDBNull(25) ? null : r.GetString(25),
        AgentCapabilities = r.IsDBNull(26) ? null : r.GetString(26),
        TodoSummary = ReadTodoSummary(r)
    };

    internal static AgentTodoSummary? ReadTodoSummary(int fieldCount, bool versionNull, long version,
        int total, int pending, int inProgress, int completed, string? activeText, bool isPartial)
    {
        if (fieldCount <= 27 || versionNull) return null;
        var active = inProgress > 0 ? activeText : null;
        if (active is { Length: > 80 }) active = active[..80];
        return new AgentTodoSummary
        {
            Version = version,
            Total = total,
            Pending = pending,
            InProgress = inProgress,
            Completed = completed,
            ActiveText = string.IsNullOrWhiteSpace(active) ? null : active.Trim(),
            IsPartial = isPartial
        };
    }

    private static AgentTodoSummary? ReadTodoSummary(DbDataReader r)
    {
        if (r.FieldCount < 34) return ReadTodoSummary(r.FieldCount, true, 0, 0, 0, 0, 0, null, false);
        return ReadTodoSummary(
            r.FieldCount,
            r.IsDBNull(27),
            r.IsDBNull(27) ? 0 : r.GetInt64(27),
            r.IsDBNull(28) ? 0 : r.GetInt32(28),
            r.IsDBNull(29) ? 0 : r.GetInt32(29),
            r.IsDBNull(30) ? 0 : r.GetInt32(30),
            r.IsDBNull(31) ? 0 : r.GetInt32(31),
            r.IsDBNull(32) ? null : r.GetString(32),
            !r.IsDBNull(33) && r.GetBoolean(33));
    }

    private static bool HasGroupFields(AgentSessionData s)
        => s.AgentsGroupID is not null || s.ParentInternalSessionId is not null ||
           s.AgentRole is not null || s.AgentCapabilities is not null;

    public async Task InsertAsync(DbConnection conn, DbTransaction tx, AgentSessionData s, CancellationToken ct)
    {
        if (DbDialect.IsPostgres(conn) && s.WorkspaceId is not null)
        {
            await PostgresLocks.TransactionAsync(conn, tx, "workspace:" + s.WorkspaceId, ct);
            await using var quota = new AgentDbCommand("SELECT w.MaxConcurrentSessions,w.IsEnabled,(SELECT COUNT(*) FROM owl.AgentSession s WHERE s.WorkspaceId=w.WorkspaceId AND s.Status IN(1,2,3,4)) FROM owl.AgentWorkspace w WHERE w.WorkspaceId=@workspace FOR UPDATE", conn, tx);
            quota.Parameters.AddWithValue("@workspace", s.WorkspaceId);
            await using var row = await quota.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct) || !row.GetBoolean(1)) throw new InvalidOperationException("El workspace no existe o esta deshabilitado.");
            if (row.GetInt32(0)>0 && Convert.ToInt64(row.GetValue(2))>=row.GetInt32(0)) throw new InvalidOperationException("El workspace ha alcanzado su limite de sesiones concurrentes.");
        }

        var groups = await AgentGroupSchema.IsAvailableAsync(conn, tx, ct);
        // El Business ya rechaza pedir grupo sin la mig. 118; esto es la ultima barrera, no un silencio.
        if (!groups && HasGroupFields(s))
            throw new InvalidOperationException("Los grupos de agentes requieren la migracion 118_AgentsGroup.");
        var groupInsert = groups ? ", AgentsGroupID, ParentInternalSessionId, AgentRole, AgentCapabilities" : "";
        var groupValues = groups ? ", @groupId, @parentId, @role, @capabilities" : "";
        await using var cmd = new AgentDbCommand($"""
            INSERT INTO owl.AgentSession
                (InternalSessionId, MachineId, OwnerUserId, IdempotencyKey, ExternalSessionId, Provider,
                 Repo, Worktree, Prompt, Status, StatusReason, LastSeq, StartedAt, EndedAt,
                 LlmTypeID, PromptID, Thinking,
                 ExternalRefType, ExternalRefId, Metadata, Title, WorkspaceId{groupInsert})
            VALUES
                (@id, @machine, @owner, @idem, @agent, @provider, @repo, @worktree, @prompt, @status,
                 @reason, @lastSeq, @startedAt, @endedAt, @llmTypeId, @promptId, @thinking,
                 @externalRefType, @externalRefId, @metadata, @title,
                 @workspaceId{groupValues});
            """, conn, tx);
        if (groups)
        {
            cmd.Parameters.AddWithValue("@groupId", (object?)s.AgentsGroupID ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@parentId", (object?)s.ParentInternalSessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@role", (object?)s.AgentRole ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@capabilities", (object?)s.AgentCapabilities ?? DBNull.Value);
        }
        cmd.Parameters.AddWithValue("@id", s.InternalSessionId);
        cmd.Parameters.AddWithValue("@machine", s.MachineId);
        cmd.Parameters.AddWithValue("@owner", s.OwnerUserId);
        cmd.Parameters.AddWithValue("@idem", s.IdempotencyKey);
        cmd.Parameters.AddWithValue("@agent", (object?)s.ExternalSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@provider", s.Provider);
        cmd.Parameters.AddWithValue("@repo", s.Repo);
        cmd.Parameters.AddWithValue("@worktree", (object?)s.Worktree ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@prompt", s.Prompt);
        cmd.Parameters.AddWithValue("@status", (int)s.Status);
        cmd.Parameters.AddWithValue("@reason", (object?)s.StatusReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastSeq", s.LastSeq);
        cmd.Parameters.AddWithValue("@startedAt", (object?)s.StartedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@endedAt", (object?)s.EndedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@llmTypeId", (object?)s.LlmTypeID ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@promptId", (object?)s.PromptID ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@thinking", (object?)s.Thinking ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@externalRefType", (object?)s.ExternalRefType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@externalRefId", (object?)s.ExternalRefId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@metadata", (object?)s.Metadata ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@title", (object?)s.Title ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@workspaceId", (object?)s.WorkspaceId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task<AgentSessionData?> GetByInternalIdAsync(DbConnection conn, string internalId, CancellationToken ct,
        bool summary = false)
        => SessionReadRetry.ExecuteAsync<AgentSessionData?>(async token =>
    {
        var groups = await AgentGroupSchema.IsAvailableAsync(conn, null, token);
        var (columns, from) = await TodoProjectionAsync(conn, null, groups, summary, token);
        await using var cmd = new AgentDbCommand(
            $"SELECT {columns} FROM {from} WHERE InternalSessionId = @id;", conn);
        cmd.Parameters.AddWithValue("@id", internalId);
        await using var r = await cmd.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? Map(r) : null;
    }, ct);

    // La clave es unica POR PROPIETARIO (mig. 027): sin el filtro, reenviar una clave ajena devolvia
    // la sesion de otro consumidor con su Prompt.
    public async Task<AgentSessionData?> GetByIdempotencyKeyAsync(DbConnection conn, DbTransaction tx,
        string ownerUserId, string key, CancellationToken ct)
    {
        await PostgresLocks.TransactionAsync(conn, tx, "session:" + ownerUserId + ":" + key, ct);

        var groups = await AgentGroupSchema.IsAvailableAsync(conn, tx, ct);
        await using var cmd = new AgentDbCommand(
            $"SELECT {SessionColumns(groups)} FROM owl.AgentSession WHERE OwnerUserId = @owner AND IdempotencyKey = @key;",
            conn, tx);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@key", key);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Map(r) : null;
    }

    // Resuelve el InternalSessionId a partir del ExternalSessionId (reconciliacion). null si no mapeado.
    // machineId null = cualquier maquina (se usa al listar sesiones nativas para marcar cuales ya
    // estan importadas, sin exigir que el cliente sepa en que maquina viven).
    public async Task<string?> ResolveInternalIdByExternalSessionAsync(DbConnection conn, string? machineId,
        string externalSessionId, CancellationToken ct)
    {
        var sql = DbDialect.Choose(conn, "SELECT TOP 1 InternalSessionId FROM owl.AgentSession WHERE ExternalSessionId = @agent", "SELECT InternalSessionId FROM owl.AgentSession WHERE ExternalSessionId = @agent");
        if (!string.IsNullOrWhiteSpace(machineId)) sql += " AND MachineId = @machine";
        await using var cmd = new AgentDbCommand(sql + (DbDialect.IsPostgres(conn) ? " LIMIT 1;" : ";"), conn);
        cmd.Parameters.AddWithValue("@agent", externalSessionId);
        if (!string.IsNullOrWhiteSpace(machineId)) cmd.Parameters.AddWithValue("@machine", machineId);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    // Fail closed even if an external thread has more than one historical mapping.
    public async Task<bool> IsNativeSessionOwnedByAnotherAsync(DbConnection conn, string provider,
        string externalSessionId, string ownerUserId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT COUNT(*) FROM owl.AgentSession
             WHERE Provider = @provider AND ExternalSessionId = @external AND OwnerUserId <> @owner;
            """, conn);
        cmd.Parameters.AddWithValue("@provider", provider);
        cmd.Parameters.AddWithValue("@external", externalSessionId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    // Keep comparisons in the database so its collation matches the individual lookups.
    public async Task<(bool Foreign, bool Imported)[]> ResolveNativeSessionsAsync(DbConnection conn,
        string provider, IReadOnlyList<string> externalIds, string ownerUserId, CancellationToken ct)
    {
        var result = new (bool Foreign, bool Imported)[externalIds.Count];
        Array.Fill(result, (true, false)); // Missing rows must never expose another owner's session.
        // Bound parameter count even if a provider disregards the requested limit.
        for (var offset = 0; offset < externalIds.Count; offset += 1000)
        {
            var count = Math.Min(1000, externalIds.Count - offset);
            var values = string.Join(", ", Enumerable.Range(0, count).Select(i => $"({i}, @id{i})"));
            await using var cmd = new AgentDbCommand($"""
                SELECT requested.idx,
                    CASE WHEN EXISTS (SELECT 1 FROM owl.AgentSession s
                        WHERE s.Provider = @provider AND s.ExternalSessionId = requested.externalId
                          AND s.OwnerUserId <> @owner) THEN 1 ELSE 0 END,
                    CASE WHEN EXISTS (SELECT 1 FROM owl.AgentSession s
                        WHERE s.ExternalSessionId = requested.externalId) THEN 1 ELSE 0 END
                FROM (VALUES {values}) AS requested(idx, externalId);
                """, conn);
            cmd.Parameters.AddWithValue("@provider", provider);
            cmd.Parameters.AddWithValue("@owner", ownerUserId);
            for (var i = 0; i < count; i++) cmd.Parameters.AddWithValue($"@id{i}", externalIds[offset + i]);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                result[offset + reader.GetInt32(0)] = (reader.GetInt32(1) != 0, reader.GetInt32(2) != 0);
        }
        return result;
    }

    public async Task SetStartedAsync(DbConnection conn, DbTransaction tx, string internalId,
        string externalSessionId, DateTime startedAt, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSession
               SET ExternalSessionId = @agent,
                   StartedAt = COALESCE(StartedAt, @startedAt),
                   Status = CASE WHEN Status IN (1, 2) THEN 3 ELSE Status END  -- Queued/Starting -> Running
             WHERE InternalSessionId = @id;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@agent", externalSessionId);
        cmd.Parameters.AddWithValue("@startedAt", startedAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Devuelve el estado anterior (null si la fila no existe) para que el Business publique solo las
    // transiciones reales. OUTPUT sin INTO exige que owl.AgentSession no tenga triggers.
    public async Task<SessionStatus?> SetStatusAsync(DbConnection conn, DbTransaction tx, string internalId,
        SessionStatus status, string? reason, DateTime? endedAt, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSession
               SET Status = @status,
                   StatusReason = @reason,
                   EndedAt = @endedAt
            OUTPUT deleted.Status
             WHERE InternalSessionId = @id;
            """, conn, tx, postgresSql: """
            WITH previous AS MATERIALIZED (SELECT InternalSessionId,Status FROM owl.AgentSession WHERE InternalSessionId=@id FOR UPDATE)
            UPDATE owl.AgentSession s SET Status=@status,StatusReason=@reason,EndedAt=@endedAt FROM previous p WHERE s.InternalSessionId=p.InternalSessionId RETURNING p.Status;
            """);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@status", (int)status);
        cmd.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@endedAt", (object?)endedAt ?? DBNull.Value);
        return await cmd.ExecuteScalarAsync(ct) is int previous ? (SessionStatus)previous : null;
    }

    // Atomically transition a stopped/completed/failed native conversation into Starting.
    // Required before dispatch so waiters do not mistake the old terminal state for
    // the completion of the resumed turn. Never overwrite a concurrent live transition.
    public async Task<bool> TryBeginResumeAsync(DbConnection conn, DbTransaction tx,
        string internalSessionId, string ownerUserId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSession
               SET Status = 2, StatusReason = NULL, EndedAt = NULL
             WHERE InternalSessionId = @id AND OwnerUserId = @owner
               AND Status IN (5, 6, 7)
               AND ExternalSessionId IS NOT NULL;
            SELECT @@ROWCOUNT;
            """, conn, tx, postgresSql: """
            WITH changed AS (UPDATE owl.AgentSession SET Status=2,StatusReason=NULL,EndedAt=NULL WHERE InternalSessionId=@id AND OwnerUserId=@owner AND Status IN(5,6,7) AND ExternalSessionId IS NOT NULL RETURNING 1) SELECT COUNT(*) FROM changed;
            """);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }
    // Mid-session: modelo y thinking (mismo proveedor). Provider/ExternalSessionId no se tocan.
    public async Task SetLlmAndThinkingAsync(DbConnection conn, DbTransaction tx, string internalId,
        int llmTypeId, string? thinking, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSession
               SET LlmTypeID = @llmTypeId,
                   Thinking = @thinking
             WHERE InternalSessionId = @id;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@llmTypeId", llmTypeId);
        cmd.Parameters.AddWithValue("@thinking", (object?)thinking ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Una maquina se desconecto: sus sesiones activas (Queued/Starting/Running/Idle)
    // pasan a Unknown hasta el proximo ReconcileSessions.
    // Devuelve cuantas sesiones cambiaron, para avisar a los clientes solo si hubo alguna.
    public async Task<int> MarkActiveUnknownForMachineAsync(DbConnection conn, string machineId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSession
               SET Status = 0, StatusReason = 'machine offline'
             WHERE MachineId = @machine AND Status IN (1, 2, 3, 4);
            """, conn);
        cmd.Parameters.AddWithValue("@machine", machineId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    // ownerUserId null = TODOS los propietarios. Solo lo usa el runtime local (reconciliacion de
    // sesiones huerfanas de la maquina), que trabaja a nivel de host, no de consumidor.
    public Task<List<AgentSessionData>> ListAsync(DbConnection conn, string? ownerUserId,
        string? machineId, bool includeCompleted, CancellationToken ct)
        => SessionReadRetry.ExecuteAsync(async token =>
    {
        var groups = await AgentGroupSchema.IsAvailableAsync(conn, null, token);
        var (columns, from) = await TodoProjectionAsync(conn, null, groups, summary: false, token);
        var sql = $"SELECT {columns} FROM {from} WHERE 1 = 1";
        if (!string.IsNullOrWhiteSpace(ownerUserId)) sql += " AND OwnerUserId = @owner";
        if (!string.IsNullOrWhiteSpace(machineId)) sql += " AND MachineId = @machine";
        if (!includeCompleted) sql += " AND Status NOT IN (5, 6, 7)";
        sql += " ORDER BY CreatedAt DESC;";

        await using var cmd = new AgentDbCommand(sql, conn);
        if (!string.IsNullOrWhiteSpace(ownerUserId)) cmd.Parameters.AddWithValue("@owner", ownerUserId);
        if (!string.IsNullOrWhiteSpace(machineId)) cmd.Parameters.AddWithValue("@machine", machineId);

        var list = new List<AgentSessionData>();
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) list.Add(Map(r));
        return list;
    }, ct);

    // SQL Server page with explicit owner boundary, workspace selector and stable tie-break.
    // COUNT and SELECT are performed on the server; no historical Prompt/Metadata is loaded
    // outside the requested page. Legacy ListAsync remains unpaged for host reconciliation.
    public Task<(List<AgentSessionData> Sessions, int Total)> ListPageAsync(
        DbConnection conn, string ownerUserId, string? machineId, string? workspaceId,
        bool onlyUnassigned, bool includeCompleted, bool includeContent, int offset, int limit, CancellationToken ct,
        int? agentsGroupId = null)
        => SessionReadRetry.ExecuteAsync(async token =>
    {
        var groups = await AgentGroupSchema.IsAvailableAsync(conn, null, token);
        if (agentsGroupId is not null && !groups)
            throw new InvalidOperationException("Los grupos de agentes requieren la migracion 118_AgentsGroup.");
        var where = " WHERE OwnerUserId = @owner";
        if (!string.IsNullOrWhiteSpace(machineId)) where += " AND MachineId = @machine";
        if (onlyUnassigned) where += " AND WorkspaceId IS NULL";
        else if (workspaceId is not null) where += " AND WorkspaceId = @workspace";
        if (agentsGroupId is not null) where += " AND AgentsGroupID = @group";
        if (!includeCompleted) where += " AND Status NOT IN (5, 6, 7)";

        var (columns, from) = await TodoProjectionAsync(conn, null, groups, summary: !includeContent, token);
        var sql = $"SELECT COUNT(*) FROM owl.AgentSession{where}; " +
                  $"SELECT {columns} FROM {from}{where} " +
                  "ORDER BY CreatedAt DESC, InternalSessionId DESC " +
                  DbDialect.Choose(conn, "OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;", "LIMIT @limit OFFSET @offset;");
        await using var cmd = new AgentDbCommand(sql, conn);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        if (!string.IsNullOrWhiteSpace(machineId)) cmd.Parameters.AddWithValue("@machine", machineId);
        if (!onlyUnassigned && workspaceId is not null) cmd.Parameters.AddWithValue("@workspace", workspaceId);
        if (agentsGroupId is not null) cmd.Parameters.AddWithValue("@group", agentsGroupId.Value);
        cmd.Parameters.AddWithValue("@offset", offset);
        cmd.Parameters.AddWithValue("@limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing session page count.");
        var total = Convert.ToInt32(reader.GetValue(0));
        if (!await reader.NextResultAsync(token)) throw new InvalidOperationException("Missing session page rows.");
        var sessions = new List<AgentSessionData>();
        while (await reader.ReadAsync(token)) sessions.Add(Map(reader));
        return (sessions, total);
    }, ct);

    // ---- grupos y arbol (mig. 118) ----
    // Todas las consultas llevan OwnerUserId: un grupo o un padre de otro propietario no existen.

    // Roster de un grupo sin Prompt ni Metadata, en orden de alta. Incluye terminales: el arbol tiene
    // que poder pintar un padre parado con hijos vivos. Total cuenta todo aunque la pagina se corte.
    public Task<(List<AgentSessionData> Sessions, int Total)> ListGroupMembersAsync(DbConnection conn,
        string ownerUserId, int agentsGroupId, int limit, CancellationToken ct)
        => SessionReadRetry.ExecuteAsync(async token =>
    {
        var sql = "SELECT COUNT(*) FROM owl.AgentSession WHERE OwnerUserId = @owner AND AgentsGroupID = @group; " +
                  $"SELECT TOP (@limit) {SessionSummaryColumns(true)} FROM owl.AgentSession " +
                  "WHERE OwnerUserId = @owner AND AgentsGroupID = @group " +
                  "ORDER BY CreatedAt ASC, InternalSessionId ASC;";
        if (DbDialect.IsPostgres(conn)) sql = "SELECT COUNT(*) FROM owl.AgentSession WHERE OwnerUserId=@owner AND AgentsGroupID=@group; " +
            $"SELECT {PostgresColumns(true, true)} FROM owl.AgentSession WHERE OwnerUserId=@owner AND AgentsGroupID=@group ORDER BY CreatedAt ASC, InternalSessionId ASC LIMIT @limit;";
        await using var cmd = new AgentDbCommand(sql, conn);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@group", agentsGroupId);
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, MaxGroupRoster));
        await using var reader = await cmd.ExecuteReaderAsync(token);
        var total = await reader.ReadAsync(token) ? Convert.ToInt32(reader.GetValue(0)) : 0;
        var sessions = new List<AgentSessionData>();
        if (await reader.NextResultAsync(token))
            while (await reader.ReadAsync(token)) sessions.Add(Map(reader));
        return (sessions, total);
    }, ct);

    // Cadena de ancestros empezando por startId (incluido), del mismo propietario, hasta maxDepth
    // saltos. Sirve para detectar ciclos (el hijo propuesto aparece en la cadena del padre propuesto)
    // y para acotar la profundidad. La recursion se corta tambien si los datos ya traian un ciclo.
    public async Task<List<string>> GetAncestorChainAsync(DbConnection conn, DbTransaction? tx,
        string ownerUserId, string startId, int maxDepth, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            WITH chain AS (
                SELECT InternalSessionId, ParentInternalSessionId, 0 AS Depth,
                       CAST(N'|' + InternalSessionId + N'|' AS NVARCHAR(4000)) AS Path
                  FROM owl.AgentSession
                 WHERE InternalSessionId = @start AND OwnerUserId = @owner
                UNION ALL
                SELECT s.InternalSessionId, s.ParentInternalSessionId, c.Depth + 1,
                       CAST(c.Path + s.InternalSessionId + N'|' AS NVARCHAR(4000))
                  FROM owl.AgentSession s
                  JOIN chain c ON s.InternalSessionId = c.ParentInternalSessionId
                 WHERE s.OwnerUserId = @owner
                   AND c.Depth < @maxDepth
                   AND CHARINDEX(N'|' + s.InternalSessionId + N'|', c.Path) = 0
            )
            SELECT InternalSessionId FROM chain ORDER BY Depth OPTION (MAXRECURSION 100);
            """, conn, tx, postgresSql: """
            WITH RECURSIVE chain AS (
            SELECT InternalSessionId,ParentInternalSessionId,0 AS Depth,'|'||InternalSessionId||'|' AS Path FROM owl.AgentSession WHERE InternalSessionId=@start AND OwnerUserId=@owner
            UNION ALL SELECT s.InternalSessionId,s.ParentInternalSessionId,c.Depth+1,c.Path||s.InternalSessionId||'|' FROM owl.AgentSession s JOIN chain c ON s.InternalSessionId=c.ParentInternalSessionId WHERE s.OwnerUserId=@owner AND c.Depth<@maxDepth AND strpos(c.Path,'|'||s.InternalSessionId||'|')=0)
            SELECT InternalSessionId FROM chain ORDER BY Depth;
            """);
        cmd.Parameters.AddWithValue("@start", startId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@maxDepth", Math.Clamp(maxDepth, 1, 64));
        var chain = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) chain.Add(reader.GetString(0));
        return chain;
    }

    public async Task<int> CountChildrenAsync(DbConnection conn, DbTransaction? tx, string ownerUserId,
        string internalSessionId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT COUNT(*) FROM owl.AgentSession WHERE OwnerUserId = @owner AND ParentInternalSessionId = @id;",
            conn, tx);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    // Une al grupo una sesion que aun no tiene ninguno (padre legacy que recibe su primer hijo).
    // Atomico: si otra peticion ya le puso grupo, no se pisa y se devuelve el que tenga.
    public async Task<int?> AssignGroupIfMissingAsync(DbConnection conn, DbTransaction tx, string ownerUserId,
        string internalSessionId, int agentsGroupId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSession
               SET AgentsGroupID = @group
             WHERE InternalSessionId = @id AND OwnerUserId = @owner AND AgentsGroupID IS NULL;
            SELECT AgentsGroupID FROM owl.AgentSession WHERE InternalSessionId = @id AND OwnerUserId = @owner;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@group", agentsGroupId);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        return await cmd.ExecuteScalarAsync(ct) is int value ? value : null;
    }

    // Reescribe la pertenencia completa (grupo, padre, rol, capacidades). Las validaciones de
    // propietario, grupo del padre y ciclos las hace el Business dentro de la misma transaccion.
    public async Task<bool> UpdateMembershipAsync(DbConnection conn, DbTransaction tx, string ownerUserId,
        string internalSessionId, int? agentsGroupId, string? parentInternalSessionId, string? role,
        string? capabilities, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSession
               SET AgentsGroupID = @group,
                   ParentInternalSessionId = @parent,
                   AgentRole = @role,
                   AgentCapabilities = @capabilities
             WHERE InternalSessionId = @id AND OwnerUserId = @owner;
            SELECT @@ROWCOUNT;
            """, conn, tx, postgresSql: """
            WITH changed AS (UPDATE owl.AgentSession SET AgentsGroupID=@group,ParentInternalSessionId=@parent,AgentRole=@role,AgentCapabilities=@capabilities WHERE InternalSessionId=@id AND OwnerUserId=@owner RETURNING 1) SELECT COUNT(*) FROM changed;
            """);
        cmd.Parameters.AddWithValue("@group", (object?)agentsGroupId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@parent", (object?)parentInternalSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@role", (object?)role ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@capabilities", (object?)capabilities ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    // Serializa los cambios de pertenencia de un propietario: sin esto, dos re-parentings cruzados
    // (A bajo B y B bajo A) validan cada uno una cadena sin ciclo y lo cierran al confirmar los dos.
    // Applock de transaccion: se libera solo con el commit/rollback.
    public async Task LockOwnerTreeAsync(DbConnection conn, DbTransaction tx, string ownerUserId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = @resource, @LockMode = N'Exclusive',
                                         @LockOwner = N'Transaction', @LockTimeout = 10000;
            IF @result < 0 THROW 50119, 'No se pudo bloquear el arbol de sesiones del propietario.', 1;
            """, conn, tx, postgresSql: """
            SELECT pg_advisory_xact_lock(hashtextextended(@resource,5181));
            """);
        // El recurso admite 255 caracteres; el owner llega a 100.
        cmd.Parameters.AddWithValue("@resource", "owl.AgentSessionTree:" + ownerUserId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Lectura de una sesion dentro de la transaccion (con bloqueo de actualizacion) para validar la
    // pertenencia sin carreras.
    public async Task<AgentSessionData?> GetForUpdateAsync(DbConnection conn, DbTransaction tx,
        string internalSessionId, CancellationToken ct)
    {
        var groups = await AgentGroupSchema.IsAvailableAsync(conn, tx, ct);
        await using var cmd = new AgentDbCommand($"SELECT {SessionSummaryColumns(groups)} FROM owl.AgentSession WITH (UPDLOCK, HOLDLOCK) WHERE InternalSessionId = @id;", conn, tx, postgresSql: $"""
            SELECT {PostgresColumns(groups, true)} FROM owl.AgentSession WHERE InternalSessionId=@id FOR UPDATE;
            """);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Map(r) : null;
    }

    // ---- salida / logs ----

    // Inserta una linea con Seq global asignado bajo lock de sesion. SourceEventId identifica el
    // evento en su productor y queda en la tabla de dedup aunque el ring-buffer pode la salida.
    // Devuelve false en replays idempotentes.
    // MessageId/Phase/Title/Detail: streaming append-only (part + final/rewrite). phase default "final".
    public async Task<bool> AppendOutputAsync(DbConnection conn, DbTransaction tx, string internalId,
        string sourceEventId, string stream, string chunk, DateTime ts, CancellationToken ct,
        string? messageId = null, string phase = "final", string? title = null, string? detail = null)
    {
        if (DbDialect.IsPostgres(conn)) return await AppendPostgresOutputAsync(conn, tx, internalId, sourceEventId, stream, chunk, ts, ct, messageId, phase, title, detail);

        var normalizedPhase = string.IsNullOrWhiteSpace(phase) ? "final" : phase.Trim();
        await using var cmd = new AgentDbCommand("""
            DECLARE @nextSeq bigint;

            -- Serializa todos los productores de una sesion: bridge, captura local y usuario.
            SELECT @nextSeq = LastSeq + 1
              FROM owl.AgentSession WITH (UPDLOCK, HOLDLOCK)
             WHERE InternalSessionId = @id;

            IF @nextSeq IS NULL
                THROW 50001, 'La sesion de agente no existe.', 1;

            IF EXISTS (
                SELECT 1
                  FROM owl.AgentSessionOutputDedup
                 WHERE InternalSessionId = @id AND SourceEventId = @sourceEventId)
            BEGIN
                SELECT CAST(0 AS bit);
                RETURN;
            END;

            INSERT INTO owl.AgentSessionOutputDedup (InternalSessionId, SourceEventId, Seq)
            VALUES (@id, @sourceEventId, @nextSeq);

            INSERT INTO owl.AgentSessionOutput
                (InternalSessionId, Seq, SourceEventId, Stream, Chunk, Ts, MessageId, Phase, Title, Detail)
            VALUES
                (@id, @nextSeq, @sourceEventId, @stream, @chunk, @ts, @messageId, @phase, @title, @detail);

            UPDATE owl.AgentSession SET LastSeq = @nextSeq WHERE InternalSessionId = @id;
            SELECT CAST(1 AS bit);
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@sourceEventId", sourceEventId);
        cmd.Parameters.AddWithValue("@stream", stream);
        cmd.Parameters.AddWithValue("@chunk", chunk ?? "");
        cmd.Parameters.AddWithValue("@ts", ts);
        cmd.Parameters.AddWithValue("@messageId", (object?)messageId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@phase", normalizedPhase);
        cmd.Parameters.AddWithValue("@title", (object?)title ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@detail", (object?)detail ?? DBNull.Value);
        return Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct));
    }

    // Inserta varias filas bajo un unico lock de sesion: un solo UPDATE de LastSeq y dedup por fila.
    // Devuelve cuantas filas se insertaron de verdad (ignora replays de SourceEventId).
    public async Task<int> AppendOutputBatchAsync(DbConnection conn, DbTransaction tx, string internalId,
        IReadOnlyList<OutputRow> rows, CancellationToken ct)
    {
        if (DbDialect.IsPostgres(conn))
        {
            var count = 0;
            foreach (var row in rows ?? [])
                if (await AppendPostgresOutputAsync(conn, tx, internalId, row.SourceEventId ?? "", string.IsNullOrWhiteSpace(row.Stream) ? "agent" : row.Stream, row.Chunk, row.Ts == default ? DateTime.UtcNow : row.Ts, ct, row.MessageId, row.Phase, row.Title, row.Detail)) count++;
            return count;
        }

        if (rows is null || rows.Count == 0) return 0;

        await using var lockCmd = new AgentDbCommand("""
            SELECT LastSeq
              FROM owl.AgentSession WITH (UPDLOCK, HOLDLOCK)
             WHERE InternalSessionId = @id;
            """, conn, tx);
        lockCmd.Parameters.AddWithValue("@id", internalId);
        var lastSeqObj = await lockCmd.ExecuteScalarAsync(ct);
        if (lastSeqObj is null || lastSeqObj is DBNull)
            throw new InvalidOperationException("La sesion de agente no existe.");
        var nextSeq = Convert.ToInt64(lastSeqObj);

        var inserted = 0;
        foreach (var row in rows)
        {
            var sourceEventId = row.SourceEventId ?? "";
            var phase = string.IsNullOrWhiteSpace(row.Phase) ? "final" : row.Phase.Trim();
            await using var cmd = new AgentDbCommand("""
                IF EXISTS (
                    SELECT 1
                      FROM owl.AgentSessionOutputDedup
                     WHERE InternalSessionId = @id AND SourceEventId = @sourceEventId)
                BEGIN
                    SELECT CAST(0 AS bit);
                    RETURN;
                END;

                DECLARE @seq bigint = @nextSeq;

                INSERT INTO owl.AgentSessionOutputDedup (InternalSessionId, SourceEventId, Seq)
                VALUES (@id, @sourceEventId, @seq);

                INSERT INTO owl.AgentSessionOutput
                    (InternalSessionId, Seq, SourceEventId, Stream, Chunk, Ts, MessageId, Phase, Title, Detail)
                VALUES
                    (@id, @seq, @sourceEventId, @stream, @chunk, @ts, @messageId, @phase, @title, @detail);

                SELECT CAST(1 AS bit);
                """, conn, tx);
            cmd.Parameters.AddWithValue("@id", internalId);
            cmd.Parameters.AddWithValue("@sourceEventId", sourceEventId);
            cmd.Parameters.AddWithValue("@nextSeq", nextSeq + 1);
            cmd.Parameters.AddWithValue("@stream", string.IsNullOrWhiteSpace(row.Stream) ? "agent" : row.Stream);
            cmd.Parameters.AddWithValue("@chunk", row.Chunk ?? "");
            cmd.Parameters.AddWithValue("@ts", row.Ts == default ? DateTime.UtcNow : row.Ts);
            cmd.Parameters.AddWithValue("@messageId", (object?)row.MessageId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@phase", phase);
            cmd.Parameters.AddWithValue("@title", (object?)row.Title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@detail", (object?)row.Detail ?? DBNull.Value);
            if (Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct)))
            {
                nextSeq++;
                inserted++;
            }
        }

        if (inserted > 0)
        {
            await using var update = new AgentDbCommand(
                "UPDATE owl.AgentSession SET LastSeq = @lastSeq WHERE InternalSessionId = @id;", conn, tx);
            update.Parameters.AddWithValue("@id", internalId);
            update.Parameters.AddWithValue("@lastSeq", nextSeq);
            await update.ExecuteNonQueryAsync(ct);
        }

        return inserted;
    }

    public async Task<List<SessionOutputData>> ListOutputAsync(DbConnection conn, string internalId,
        long afterSeq, int maxLines, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            SELECT TOP (@max) InternalSessionId, Seq, Stream, Chunk, Ts, MessageId, Phase, Title, Detail
            FROM owl.AgentSessionOutput
            WHERE InternalSessionId = @id AND Seq > @after
            ORDER BY Seq ASC;
            """, """
            SELECT InternalSessionId, Seq, Stream, Chunk, Ts, MessageId, Phase, Title, Detail
            FROM owl.AgentSessionOutput
            WHERE InternalSessionId = @id AND Seq > @after
            ORDER BY Seq ASC LIMIT @max;
            """), conn);
        cmd.Parameters.AddWithValue("@max", maxLines <= 0 ? 500 : maxLines);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@after", afterSeq);

        var list = new List<SessionOutputData>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new SessionOutputData
            {
                InternalSessionId = r.GetString(0),
                Seq = r.GetInt64(1),
                Stream = r.GetString(2),
                Chunk = r.GetString(3),
                Ts = r.GetDateTime(4),
                MessageId = r.IsDBNull(5) ? null : r.GetString(5),
                Phase = r.IsDBNull(6) || string.IsNullOrWhiteSpace(r.GetString(6)) ? "final" : r.GetString(6),
                Title = r.IsDBNull(7) ? null : r.GetString(7),
                Detail = r.IsDBNull(8) ? null : r.GetString(8)
            });
        return list;
    }

    // Los cambios de fichero no son parte del ring-buffer de chat. La consulta dedicada mantiene
    // la cronología completa aun cuando los mensajes antiguos ya se hayan podado.
    public async Task<List<SessionFileChangeData>> ListFileChangesAsync(DbConnection conn, string internalId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT Seq, Chunk, Ts
            FROM owl.AgentSessionOutput
            WHERE InternalSessionId = @id AND Stream = 'files'
            ORDER BY Seq ASC;
            """, conn);
        cmd.Parameters.AddWithValue("@id", internalId);
        var list = new List<SessionFileChangeData>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            try
            {
                var value = System.Text.Json.JsonSerializer.Deserialize<Contracts.Agents.SessionFileChangePayload>(r.GetString(1));
                if (value is not null) list.Add(new SessionFileChangeData
                {
                    Seq = r.GetInt64(0), Path = value.Path, Kind = value.Kind, Diff = value.Diff, Ts = r.GetDateTime(2)
                });
            }
            catch (System.Text.Json.JsonException) { /* fila legacy/corrupta: no rompe el panel */ }
        }
        return list;
    }

    // Poda por mensajes logicos: conserva los ultimos 'keep' mensajes (DENSE_RANK por MIN(Seq)
    // de cada MessageId). Filas legacy sin MessageId = un mensaje por fila. Stream 'files' excluido.
    public async Task PruneOutputAsync(DbConnection conn, DbTransaction tx, string internalId, int keep, CancellationToken ct)
    {
        if (keep <= 0) return;
        await using var cmd = new AgentDbCommand("""
            ;WITH MessageGroups AS (
                SELECT InternalSessionId,
                       COALESCE(MessageId, N'#' + CONVERT(nvarchar(30), Seq)) AS MsgKey,
                       MIN(Seq) AS MinSeq
                FROM owl.AgentSessionOutput
                WHERE InternalSessionId = @id AND Stream <> 'files'
                GROUP BY InternalSessionId, COALESCE(MessageId, N'#' + CONVERT(nvarchar(30), Seq))
            ),
            RankedMessages AS (
                SELECT MsgKey,
                       DENSE_RANK() OVER (ORDER BY MinSeq DESC) AS MessageRank
                FROM MessageGroups
            ),
            Doomed AS (
                SELECT g.InternalSessionId, o.Seq
                FROM MessageGroups g
                INNER JOIN RankedMessages r ON r.MsgKey = g.MsgKey
                INNER JOIN owl.AgentSessionOutput o
                    ON o.InternalSessionId = g.InternalSessionId
                   AND COALESCE(o.MessageId, N'#' + CONVERT(nvarchar(30), o.Seq)) = g.MsgKey
                WHERE r.MessageRank > @keep
                  AND o.Stream <> 'files'
            )
            DELETE target
            FROM owl.AgentSessionOutput AS target
            INNER JOIN Doomed d
                ON d.InternalSessionId = target.InternalSessionId AND d.Seq = target.Seq;
            """, conn, tx, postgresSql: """
            WITH messages AS (SELECT COALESCE(MessageId,'#'||Seq::text) key,MIN(Seq) firstseq FROM owl.AgentSessionOutput WHERE InternalSessionId=@id AND Stream<>'files' GROUP BY COALESCE(MessageId,'#'||Seq::text)), ranked AS (SELECT key,DENSE_RANK() OVER(ORDER BY firstseq DESC) rank FROM messages)
            DELETE FROM owl.AgentSessionOutput o USING ranked r WHERE o.InternalSessionId=@id AND o.Stream<>'files' AND COALESCE(o.MessageId,'#'||o.Seq::text)=r.key AND r.rank>@keep;
            """);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@keep", keep);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Tope duro por filas (independiente de MessageId). Conserva las ultimas 'keep' lineas no-files.
    public async Task PruneOutputRowsAsync(DbConnection conn, DbTransaction tx, string internalId, int keep, CancellationToken ct)
    {
        if (keep <= 0) return;
        await using var cmd = new AgentDbCommand("""
            ;WITH RankedOutput AS (
                SELECT InternalSessionId, Seq,
                       ROW_NUMBER() OVER (ORDER BY Seq DESC) AS RowNumber
                FROM owl.AgentSessionOutput
                WHERE InternalSessionId = @id AND Stream <> 'files'
            )
            DELETE target
            FROM owl.AgentSessionOutput AS target
            INNER JOIN RankedOutput AS ranked
                ON ranked.InternalSessionId = target.InternalSessionId AND ranked.Seq = target.Seq
            WHERE ranked.RowNumber > @keep;
            """, conn, tx, postgresSql: """
            WITH ranked AS (SELECT Seq,ROW_NUMBER() OVER(ORDER BY Seq DESC) rank FROM owl.AgentSessionOutput WHERE InternalSessionId=@id AND Stream<>'files') DELETE FROM owl.AgentSessionOutput o USING ranked r WHERE o.InternalSessionId=@id AND o.Seq=r.Seq AND r.rank>@keep;
            """);
        cmd.Parameters.AddWithValue("@id", internalId);
        cmd.Parameters.AddWithValue("@keep", keep);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

// Fila de salida para AppendOutputBatchAsync (streaming multi-row bajo un solo lock).
public sealed record OutputRow(
    string SourceEventId,
    string Stream,
    string Chunk,
    DateTime Ts,
    string? MessageId = null,
    string Phase = "final",
    string? Title = null,
    string? Detail = null);

