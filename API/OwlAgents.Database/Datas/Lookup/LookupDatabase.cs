using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Lookup;

namespace OwlAgents.Database.Datas.Lookup;

// Catalogo de proveedores, modelos y skills del servidor de agentes (owl.AgentProviderType /
// owl.LlmType / owl.Skill). dbo.Repo y owl.BranchType se quedaron en the issue tracker. owl.Skill y
// owl.TicketStatus son tablas de the issue tracker: OwlAgents lista las dos, lee y actualiza Description/Value
// de la primera para el cliente de agentes, y de la segunda solo lee el catalogo para los presets
// de sesion (mig. 111). Ninguna otra tabla del dominio de tickets se consulta aqui.
public sealed class LookupDatabase
{
    public async Task<List<AgentProviderTypeData>> ListAgentProviderTypesAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT AgentProviderTypeID, Name, ProviderKey FROM owl.AgentProviderType ORDER BY AgentProviderTypeID;", conn);
        var list = new List<AgentProviderTypeData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new AgentProviderTypeData
            {
                AgentProviderTypeID = reader.GetInt32(0),
                Name = reader.GetString(1),
                ProviderKey = reader.GetString(2)
            });
        return list;
    }

    // Modelos LLM (JOIN con el proveedor para exponer ProviderKey). Filtro opcional por proveedor.
    public async Task<List<LlmTypeData>> ListLlmTypesAsync(DbConnection conn, int? agentProviderTypeId, CancellationToken ct)
    {
        var sql = """
            SELECT l.LlmTypeID, l.AgentProviderTypeID, l.Name, a.ProviderKey, l.ModelId, l.ThinkingOptions
            FROM owl.LlmType l
            JOIN owl.AgentProviderType a ON a.AgentProviderTypeID = l.AgentProviderTypeID
            """;
        if (agentProviderTypeId is not null) sql += " WHERE l.AgentProviderTypeID = @provider";
        sql += " ORDER BY l.LlmTypeID;";

        await using var cmd = new AgentDbCommand(sql, conn);
        if (agentProviderTypeId is not null) cmd.Parameters.AddWithValue("@provider", agentProviderTypeId.Value);

        var list = new List<LlmTypeData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(MapLlmType(reader));
        return list;
    }

    public async Task<LlmTypeData?> GetLlmTypeByIdAsync(DbConnection conn, int llmTypeId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT l.LlmTypeID, l.AgentProviderTypeID, l.Name, a.ProviderKey, l.ModelId, l.ThinkingOptions
            FROM owl.LlmType l
            JOIN owl.AgentProviderType a ON a.AgentProviderTypeID = l.AgentProviderTypeID
            WHERE l.LlmTypeID = @id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", llmTypeId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapLlmType(reader) : null;
    }

    private static LlmTypeData MapLlmType(DbDataReader r) => new()
    {
        LlmTypeID = r.GetInt32(0),
        AgentProviderTypeID = r.GetInt32(1),
        Name = r.GetString(2),
        ProviderKey = r.GetString(3),
        ModelId = r.IsDBNull(4) ? null : r.GetString(4),
        ThinkingOptions = r.IsDBNull(5) ? null : r.GetString(5)
    };

    /// <summary>
    /// Alta/actualizacion de un modelo del catalogo por (AgentProviderTypeID, ModelId): es la clave
    /// natural con la que lo identifica el runtime. Devuelve true si fue INSERT.
    /// Name y ThinkingOptions se refrescan con lo que devuelve el CLI (ThinkingOptions solo si viene).
    /// </summary>
    public async Task<bool> UpsertLlmTypeAsync(
        DbConnection conn,
        DbTransaction tx,
        int agentProviderTypeId,
        string modelId,
        string name,
        string? thinkingOptions,
        CancellationToken ct)
    {
        await PostgresLocks.TransactionAsync(conn, tx, "model-provider:" + agentProviderTypeId, ct);

        await using var cmd = new AgentDbCommand("""
            -- UQ_LlmType_Provider_Name no deja dos modelos del mismo proveedor con el mismo nombre, y
            -- cuando un CLI cambia el ModelId conservando el nombre (claude-fable-5 -> claude-fable-5-1)
            -- la fila vieja sigue ocupandolo: el INSERT reventaba con 500 porque el barrido de los que
            -- ya no vienen corre DESPUES. Se le cuelga su ModelId para liberar el nombre; si la vieja
            -- sobra, el barrido la borra igual, y si esta en uso (FK de owl.Agent / owl.AgentSession)
            -- se queda ya distinguible. El sufijo es estable: al siguiente sync su nombre ya no choca.
            UPDATE owl.LlmType
               SET Name = LEFT(Name + N' (' + ModelId + N')', 200)
             WHERE AgentProviderTypeID = @provider
               AND Name = @name
               AND ModelId IS NOT NULL
               AND ModelId <> @modelId;

            UPDATE owl.LlmType
               SET Name = @name,
                   ThinkingOptions = COALESCE(@thinking, ThinkingOptions)
             WHERE AgentProviderTypeID = @provider AND ModelId = @modelId;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO owl.LlmType (AgentProviderTypeID, Name, ModelId, ThinkingOptions)
                VALUES (@provider, @name, @modelId, @thinking);
                SELECT 1;
            END
            ELSE SELECT 0;
            """, conn, tx, postgresSql: """
            UPDATE owl.LlmType SET Name=LEFT(Name, GREATEST(0,97-length(ModelId)))||' ('||ModelId||')' WHERE AgentProviderTypeID=@provider AND Name=@name AND ModelId IS NOT NULL AND ModelId<>@modelId;
            WITH updated AS (UPDATE owl.LlmType SET Name=@name,ThinkingOptions=COALESCE(@thinking,ThinkingOptions) WHERE AgentProviderTypeID=@provider AND ModelId=@modelId RETURNING 1), inserted AS (INSERT INTO owl.LlmType(AgentProviderTypeID,Name,ModelId,ThinkingOptions) SELECT @provider,@name,@modelId,@thinking WHERE NOT EXISTS(SELECT 1 FROM updated) RETURNING 1) SELECT CASE WHEN EXISTS(SELECT 1 FROM inserted) THEN 1 ELSE 0 END;
            """);
        cmd.Parameters.AddWithValue("@provider", agentProviderTypeId);
        cmd.Parameters.AddWithValue("@modelId", modelId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@thinking", (object?)thinkingOptions ?? DBNull.Value);
        var inserted = await cmd.ExecuteScalarAsync(ct);
        return inserted is int flag && flag == 1;
    }

    /// <summary>
    /// Borra los modelos de un proveedor que el CLI ya NO devuelve (incluidos los que no tienen
    /// ModelId, que ninguna lista puede confirmar). Nunca borra un modelo referenciado: owl.Agent
    /// (FK_Agent_LlmType, NOT NULL) y owl.AgentSession (FK_AgentSession_LlmType) apuntan a
    /// owl.LlmType, y una sesion historica tiene que seguir sabiendo con que modelo se lanzo; esos
    /// se cuentan aparte en <c>InUse</c> y se quedan.
    /// El llamador SOLO debe invocarlo con proveedores cuyo CLI respondio: sin
    /// <paramref name="keepModelIds"/> no hay lista con la que comparar y no se borra nada.
    /// </summary>
    public async Task<(int Deleted, int InUse)> DeleteMissingLlmTypesAsync(
        DbConnection conn,
        DbTransaction tx,
        int agentProviderTypeId,
        IReadOnlyCollection<string> keepModelIds,
        CancellationToken ct)
    {
        if (keepModelIds.Count == 0) return (0, 0);

        var keep = keepModelIds.ToList();
        var placeholders = string.Join(", ", keep.Select((_, index) => $"@keep{index}"));
        // "Sobra" = del proveedor y fuera de la lista del CLI. El mismo predicado sirve para el
        // DELETE y para contar los que se salvan por estar en uso.
        var missing = $"""
            l.AgentProviderTypeID = @provider
              AND (l.ModelId IS NULL OR l.ModelId NOT IN ({placeholders}))
            """;

        await using var cmd = new AgentDbCommand($"""
            DELETE l
              FROM owl.LlmType l
             WHERE {missing}
               AND NOT EXISTS (SELECT 1 FROM owl.Agent a WHERE a.LlmTypeID = l.LlmTypeID)
               AND NOT EXISTS (SELECT 1 FROM owl.AgentSession s WHERE s.LlmTypeID = l.LlmTypeID);

            DECLARE @deleted INT = @@ROWCOUNT;

            SELECT @deleted AS Deleted,
                   (SELECT COUNT(*) FROM owl.LlmType l WHERE {missing}) AS InUse;
            """, conn, tx, postgresSql: $"""
            WITH deleted AS (DELETE FROM owl.LlmType l WHERE {missing} AND NOT EXISTS(SELECT 1 FROM owl.Agent a WHERE a.LlmTypeID=l.LlmTypeID) AND NOT EXISTS(SELECT 1 FROM owl.AgentSession s WHERE s.LlmTypeID=l.LlmTypeID) RETURNING LlmTypeID) SELECT (SELECT COUNT(*) FROM deleted), (SELECT COUNT(*) FROM owl.LlmType l WHERE {missing} AND (EXISTS(SELECT 1 FROM owl.Agent a WHERE a.LlmTypeID=l.LlmTypeID) OR EXISTS(SELECT 1 FROM owl.AgentSession s WHERE s.LlmTypeID=l.LlmTypeID)));
            """);
        cmd.Parameters.AddWithValue("@provider", agentProviderTypeId);
        for (var index = 0; index < keep.Count; index++)
            cmd.Parameters.AddWithValue($"@keep{index}", keep[index]);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return (0, 0);
        // Lo que queda "sobrando" tras el DELETE es exactamente lo que se salvo por estar en uso.
        return (Convert.ToInt32(reader.GetValue(0)), Convert.ToInt32(reader.GetValue(1)));
    }

    // Catalogo de estados de ticket (owl.TicketStatus). Es tabla de the issue tracker y se lee en solo lectura,
    // igual que owl.Skill: la pestaña Sesiones necesita los estados para atar un preset a una fase.
    public async Task<List<TicketStatusData>> ListTicketStatusesAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("SELECT TicketStatusID, Value FROM owl.TicketStatus ORDER BY Value;", conn);
        var list = new List<TicketStatusData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new TicketStatusData
            {
                TicketStatusID = reader.GetInt32(0),
                Value = reader.GetString(1)
            });
        return list;
    }

    public async Task<List<SkillData>> ListSkillsAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("SELECT SkillID, Name, Description FROM owl.Skill ORDER BY Name;", conn);
        var list = new List<SkillData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new SkillData
            {
                SkillID = reader.GetInt32(0),
                Name = reader.GetString(1),
                Description = reader.IsDBNull(2) ? null : reader.GetString(2)
            });
        return list;
    }

    // Fila completa de una skill, con el markdown (Value). Fuera del listado a proposito: ese va en
    // la cache de arranque del escritorio y no debe arrastrar el texto de todas las skills.
    public async Task<SkillDetailData?> GetSkillAsync(DbConnection conn, int skillId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT SkillID, Name, Description, Value, ModifiedDate FROM owl.Skill WHERE SkillID = @skillId;", conn);
        cmd.Parameters.AddWithValue("@skillId", skillId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new SkillDetailData
        {
            SkillID = reader.GetInt32(0),
            Name = reader.GetString(1),
            Description = reader.IsDBNull(2) ? null : reader.GetString(2),
            Value = reader.IsDBNull(3) ? null : reader.GetString(3),
            ModifiedDate = reader.GetDateTime(4)
        };
    }

    // Description + Value de una skill ya existente. ModifiedDate lo pone el trigger owl.TR_Skill_ModifiedDate.
    public async Task<int> UpdateSkillAsync(
        DbConnection conn,
        DbTransaction tx,
        int skillId,
        string? description,
        string? value,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "UPDATE owl.Skill SET Description = @description, Value = @value WHERE SkillID = @skillId;", conn, tx);
        cmd.Parameters.AddWithValue("@skillId", skillId);
        cmd.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@value", (object?)value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
