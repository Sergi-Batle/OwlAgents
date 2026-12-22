using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Database.Datas.Agent;

/// <summary>Acceso a owl.Agent. Las escrituras reciben la transaccion abierta por Business.</summary>
public sealed class AgentConfigDatabase
{
    public async Task<List<AgentConfigData>> ListAsync(DbConnection conn, CancellationToken ct)
    {
        // LEFT JOIN a proposito: FK_Agent_LlmType deberia impedir un modelo inexistente, pero si
        // alguna vez la relacion se rompiera (restauracion parcial, FK retirada), un INNER haria
        // desaparecer la fila y nombrarla daria "agente desconocido". Con LEFT sale sin proveedor y
        // el arranque puede decir lo que de verdad pasa: su modelo no esta en el catalogo.
        await using var cmd = new AgentDbCommand("""
            SELECT a.AgentConfigID, a.LlmTypeID, l.Name, a.Name, a.Description,
                   a.DefaultThinking, p.ProviderKey, l.ModelId, l.ThinkingOptions
            FROM owl.Agent a
            LEFT JOIN owl.LlmType l ON l.LlmTypeID = a.LlmTypeID
            LEFT JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
            ORDER BY a.AgentConfigID DESC;
            """, conn);

        var list = new List<AgentConfigData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Read(reader));
        return list;
    }

    public async Task<AgentConfigData?> GetByIdAsync(DbConnection conn, int agentConfigId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT a.AgentConfigID, a.LlmTypeID, l.Name, a.Name, a.Description,
                   a.DefaultThinking, p.ProviderKey, l.ModelId, l.ThinkingOptions
            FROM owl.Agent a
            LEFT JOIN owl.LlmType l ON l.LlmTypeID = a.LlmTypeID
            LEFT JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
            WHERE a.AgentConfigID = @id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", agentConfigId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>
    /// Existencia del modelo y sus niveles de thinking en una sola consulta: Business necesita las
    /// dos cosas para validar el DefaultThinking que se quiere guardar.
    /// </summary>
    public async Task<(bool Exists, string? ThinkingOptions)> GetLlmTypeThinkingOptionsAsync(
        DbConnection conn, DbTransaction tx, int llmTypeId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT ThinkingOptions FROM owl.LlmType WHERE LlmTypeID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", llmTypeId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return (false, null);
        return (true, reader.IsDBNull(0) ? null : reader.GetString(0));
    }

    public async Task<int> InsertAsync(
        DbConnection conn,
        DbTransaction tx,
        int llmTypeId,
        string name,
        string? description,
        string? defaultThinking,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            INSERT INTO owl.Agent (LlmTypeID, Name, Description, DefaultThinking)
            VALUES (@llmTypeId, @name, @description, @defaultThinking);
            SELECT CONVERT(INT, SCOPE_IDENTITY());
            """, """
            INSERT INTO owl.Agent (LlmTypeID, Name, Description, DefaultThinking)
            VALUES (@llmTypeId, @name, @description, @defaultThinking) RETURNING AgentConfigID;
            """), conn, tx);
        cmd.Parameters.AddWithValue("@llmTypeId", llmTypeId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@defaultThinking", (object?)defaultThinking ?? DBNull.Value);
        return (int)(await cmd.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("No se pudo obtener el AgentConfigID creado."));
    }

    public async Task<bool> UpdateAsync(
        DbConnection conn,
        DbTransaction tx,
        int agentConfigId,
        int llmTypeId,
        string name,
        string? description,
        string? defaultThinking,
        CancellationToken ct)
    {
        // DefaultThinking se escribe tal cual, sin COALESCE: un cliente que no lo mande lo borra, y
        // esa es la unica forma de poder quitarlo. Por eso OwlDesktop tiene que reenviarlo.
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.Agent
            SET LlmTypeID = @llmTypeId,
                Name = @name,
                Description = @description,
                DefaultThinking = @defaultThinking
            WHERE AgentConfigID = @id;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", agentConfigId);
        cmd.Parameters.AddWithValue("@llmTypeId", llmTypeId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@defaultThinking", (object?)defaultThinking ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<List<AgentPromptData>> ListPromptsAsync(DbConnection conn, int agentId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT ap.AgentPromptID, ap.AgentID, ap.PromptID, p.Name
            FROM owl.AgentPrompt ap
            JOIN owl.Prompt p ON p.PromptID = ap.PromptID
            WHERE ap.AgentID = @agentId
            ORDER BY p.Name, p.PromptID;
            """, conn);
        cmd.Parameters.AddWithValue("@agentId", agentId);

        var prompts = new List<AgentPromptData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            prompts.Add(ReadPrompt(reader));
        return prompts;
    }

    public async Task<bool> AgentExistsAsync(DbConnection conn, DbTransaction tx, int agentId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT 1 WHERE EXISTS (SELECT 1 FROM owl.Agent WHERE AgentConfigID = @id);", conn, tx);
        cmd.Parameters.AddWithValue("@id", agentId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<bool> PromptExistsAsync(DbConnection conn, DbTransaction tx, int promptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT 1 WHERE EXISTS (SELECT 1 FROM owl.Prompt WHERE PromptID = @id);", conn, tx);
        cmd.Parameters.AddWithValue("@id", promptId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<bool> PromptAssignedAsync(DbConnection conn, DbTransaction tx, int agentId, int promptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT 1 WHERE EXISTS (
                SELECT 1 FROM owl.AgentPrompt WHERE AgentID = @agentId AND PromptID = @promptId
            );
            """, conn, tx);
        cmd.Parameters.AddWithValue("@agentId", agentId);
        cmd.Parameters.AddWithValue("@promptId", promptId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<int> InsertPromptAsync(DbConnection conn, DbTransaction tx, int agentId, int promptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            INSERT INTO owl.AgentPrompt (AgentID, PromptID) VALUES (@agentId, @promptId);
            SELECT CONVERT(INT, SCOPE_IDENTITY());
            """, """
            INSERT INTO owl.AgentPrompt (AgentID, PromptID) VALUES (@agentId, @promptId) RETURNING AgentPromptID;
            """), conn, tx);
        cmd.Parameters.AddWithValue("@agentId", agentId);
        cmd.Parameters.AddWithValue("@promptId", promptId);
        return (int)(await cmd.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("No se pudo obtener el AgentPromptID creado."));
    }

    public async Task<AgentPromptData?> GetPromptByIdAsync(DbConnection conn, int agentPromptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT ap.AgentPromptID, ap.AgentID, ap.PromptID, p.Name
            FROM owl.AgentPrompt ap
            JOIN owl.Prompt p ON p.PromptID = ap.PromptID
            WHERE ap.AgentPromptID = @id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", agentPromptId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadPrompt(reader) : null;
    }

    public async Task<bool> DeletePromptAsync(DbConnection conn, DbTransaction tx, int agentPromptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "DELETE FROM owl.AgentPrompt WHERE AgentPromptID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", agentPromptId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    // LlmTypeName y ProviderKey son nulables por el LEFT JOIN: la configuracion huerfana se lee
    // con los dos vacios y es el cliente quien decide que no se puede arrancar con ella.
    private static AgentConfigData Read(DbDataReader reader) => new()
    {
        AgentConfigID = reader.GetInt32(0),
        LlmTypeID = reader.GetInt32(1),
        LlmTypeName = reader.IsDBNull(2) ? "" : reader.GetString(2),
        Name = reader.GetString(3),
        Description = reader.IsDBNull(4) ? null : reader.GetString(4),
        DefaultThinking = reader.IsDBNull(5) ? null : reader.GetString(5),
        ProviderKey = reader.IsDBNull(6) ? "" : reader.GetString(6),
        ModelId = reader.IsDBNull(7) ? null : reader.GetString(7),
        ThinkingOptions = reader.IsDBNull(8) ? null : reader.GetString(8)
    };

    private static AgentPromptData ReadPrompt(DbDataReader reader) => new()
    {
        AgentPromptID = reader.GetInt32(0),
        AgentID = reader.GetInt32(1),
        PromptID = reader.GetInt32(2),
        PromptName = reader.IsDBNull(3) ? "" : reader.GetString(3)
    };
}
