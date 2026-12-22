using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

// Acceso a owl.AgentsGroup (mig. 118). Toda consulta lleva OwnerUserId: un grupo de otro propietario
// se trata como inexistente. Las escrituras reciben la DbTransaction del Business.
public sealed class AgentsGroupDatabase
{
    // Constante interpolable (regla de SessionColumns): los valores siempre por parametro.
    private const string GroupColumns = """
        g.AgentsGroupID, g.OwnerUserId, g.Name, g.Description, g.MessagePolicy, g.Metadata, g.CreatedAt,
        g.UpdatedAt,
        (SELECT COUNT(*) FROM owl.AgentSession s
          WHERE s.AgentsGroupID = g.AgentsGroupID AND s.OwnerUserId = g.OwnerUserId) AS SessionCount,
        (SELECT COUNT(*) FROM owl.AgentSession s
          WHERE s.AgentsGroupID = g.AgentsGroupID AND s.OwnerUserId = g.OwnerUserId
            AND s.Status NOT IN (5, 6, 7)) AS ActiveSessionCount
        """;

    private static AgentsGroupData Map(DbDataReader r) => new()
    {
        AgentsGroupID = r.GetInt32(0),
        OwnerUserId = r.GetString(1),
        Name = r.GetString(2),
        Description = r.IsDBNull(3) ? null : r.GetString(3),
        MessagePolicy = r.GetString(4),
        Metadata = r.IsDBNull(5) ? null : r.GetString(5),
        CreatedAt = r.GetDateTime(6),
        UpdatedAt = r.GetDateTime(7),
        SessionCount = Convert.ToInt32(r.GetValue(8)),
        ActiveSessionCount = Convert.ToInt32(r.GetValue(9))
    };

    public async Task<AgentsGroupData?> GetAsync(DbConnection conn, DbTransaction? tx, string ownerUserId,
        int agentsGroupId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            $"SELECT {GroupColumns} FROM owl.AgentsGroup g WHERE g.AgentsGroupID = @id AND g.OwnerUserId = @owner;",
            conn, tx);
        cmd.Parameters.AddWithValue("@id", agentsGroupId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Map(r) : null;
    }

    public async Task<AgentsGroupData?> GetByNameAsync(DbConnection conn, DbTransaction? tx, string ownerUserId,
        string name, CancellationToken ct)
    {
        await PostgresLocks.TransactionAsync(conn,tx,"group:"+ownerUserId+":"+name,ct);

        await using var cmd = new AgentDbCommand(
            $"SELECT {GroupColumns} FROM owl.AgentsGroup g WHERE g.OwnerUserId = @owner AND g.Name = @name;",
            conn, tx);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@name", name);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Map(r) : null;
    }

    // Los mas recientes primero. Filtro opcional por nombre (subcadena literal, LIKE escapado).
    public async Task<(List<AgentsGroupData> Groups, int Total)> ListAsync(DbConnection conn, string ownerUserId,
        string? nameContains, int offset, int limit, CancellationToken ct)
    {
        var where = " WHERE g.OwnerUserId = @owner";
        if (!string.IsNullOrWhiteSpace(nameContains)) where += DbDialect.Choose(conn," AND g.Name LIKE @name ESCAPE N'\\'"," AND g.Name LIKE @name ESCAPE '\\'");
        await using var cmd = new AgentDbCommand(
            $"SELECT COUNT(*) FROM owl.AgentsGroup g{where}; " +
            $"SELECT {GroupColumns} FROM owl.AgentsGroup g{where} " +
            DbDialect.Choose(conn,"ORDER BY g.UpdatedAt DESC, g.AgentsGroupID DESC OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;","ORDER BY g.UpdatedAt DESC, g.AgentsGroupID DESC LIMIT @limit OFFSET @offset;"),
            conn);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        if (!string.IsNullOrWhiteSpace(nameContains))
            cmd.Parameters.AddWithValue("@name", "%" + EscapeLike(nameContains.Trim()) + "%");
        cmd.Parameters.AddWithValue("@offset", offset);
        cmd.Parameters.AddWithValue("@limit", limit);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var total = await r.ReadAsync(ct) ? Convert.ToInt32(r.GetValue(0)) : 0;
        var groups = new List<AgentsGroupData>();
        if (await r.NextResultAsync(ct))
            while (await r.ReadAsync(ct)) groups.Add(Map(r));
        return (groups, total);
    }

    public async Task<int> InsertAsync(DbConnection conn, DbTransaction tx, string ownerUserId, string name,
        string? description, string messagePolicy, string? metadata, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            INSERT INTO owl.AgentsGroup (OwnerUserId, Name, Description, MessagePolicy, Metadata)
            OUTPUT inserted.AgentsGroupID
            VALUES (@owner, @name, @description, @policy, @metadata);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentsGroup(OwnerUserId,Name,Description,MessagePolicy,Metadata) VALUES(@owner,@name,@description,@policy,@metadata)
            RETURNING AgentsGroupID;
            """);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@policy", messagePolicy);
        cmd.Parameters.AddWithValue("@metadata", (object?)metadata ?? DBNull.Value);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    // Parcial: un null conserva lo guardado (COALESCE), igual que UpdateAgentSessionConfigRq.
    // clearDescription/clearMetadata permiten vaciar explicitamente esos dos campos opcionales.
    public async Task<bool> UpdateAsync(DbConnection conn, DbTransaction tx, string ownerUserId, int agentsGroupId,
        string? name, string? description, bool clearDescription, string? messagePolicy, string? metadata,
        bool clearMetadata, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentsGroup
               SET Name = COALESCE(@name, Name),
                   Description = CASE WHEN @clearDescription = 1 THEN NULL ELSE COALESCE(@description, Description) END,
                   MessagePolicy = COALESCE(@policy, MessagePolicy),
                   Metadata = CASE WHEN @clearMetadata = 1 THEN NULL ELSE COALESCE(@metadata, Metadata) END,
                   UpdatedAt = SYSUTCDATETIME()
             WHERE AgentsGroupID = @id AND OwnerUserId = @owner;
            SELECT @@ROWCOUNT;
            """, conn, tx, postgresSql: """
            WITH updated AS (
             UPDATE owl.AgentsGroup SET Name=COALESCE(@name,Name),Description=CASE WHEN @clearDescription THEN NULL ELSE COALESCE(@description,Description) END,
             MessagePolicy=COALESCE(@policy,MessagePolicy),Metadata=CASE WHEN @clearMetadata THEN NULL ELSE COALESCE(@metadata,Metadata) END,UpdatedAt=now()
             WHERE AgentsGroupID=@id AND OwnerUserId=@owner RETURNING 1
            ) SELECT count(*) FROM updated;
            """);
        cmd.Parameters.AddWithValue("@id", agentsGroupId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@name", (object?)name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@clearDescription", clearDescription);
        cmd.Parameters.AddWithValue("@policy", (object?)messagePolicy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@metadata", (object?)metadata ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@clearMetadata", clearMetadata);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    // Marca de uso: un grupo que recibe sesiones sube en el listado "mas recientes primero".
    public async Task TouchAsync(DbConnection conn, DbTransaction tx, string ownerUserId, int agentsGroupId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            DbDialect.Choose(conn, "UPDATE owl.AgentsGroup SET UpdatedAt = SYSUTCDATETIME() WHERE AgentsGroupID = @id AND OwnerUserId = @owner;", "UPDATE owl.AgentsGroup SET UpdatedAt = CURRENT_TIMESTAMP WHERE AgentsGroupID = @id AND OwnerUserId = @owner;"),
            conn, tx);
        cmd.Parameters.AddWithValue("@id", agentsGroupId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Solo grupos vacios: las sesiones historicas conservan su grupo (sin cascada ni SET NULL).
    public async Task<bool> DeleteIfEmptyAsync(DbConnection conn, DbTransaction tx, string ownerUserId,
        int agentsGroupId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            DELETE FROM owl.AgentsGroup
             WHERE AgentsGroupID = @id AND OwnerUserId = @owner
               AND NOT EXISTS (SELECT 1 FROM owl.AgentSession s WHERE s.AgentsGroupID = @id);
            SELECT @@ROWCOUNT;
            """, conn, tx, postgresSql: """
            WITH deleted AS (
             DELETE FROM owl.AgentsGroup WHERE AgentsGroupID=@id AND OwnerUserId=@owner
             AND NOT EXISTS(SELECT 1 FROM owl.AgentSession s WHERE s.AgentsGroupID=@id) RETURNING 1
            ) SELECT count(*) FROM deleted;
            """);
        cmd.Parameters.AddWithValue("@id", agentsGroupId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
}
