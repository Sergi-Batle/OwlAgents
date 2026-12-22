using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;

namespace OwlAgents.Database.Datas.Agents;

// Acceso a owl.AgentWorkspace (mig. 026). El catalogo se puede sembrar por SQL y ampliar desde la API.
public sealed class AgentWorkspaceDatabase
{
    private const string WorkspaceColumns =
        "WorkspaceId, Name, RootPath, AllowedProviders, MaxConcurrentSessions, IsEnabled, CreatedAt";

    private static readonly int[] ActiveStatuses =
    [
        (int)SessionStatus.Queued, (int)SessionStatus.Starting, (int)SessionStatus.Running,
        (int)SessionStatus.Idle
    ];

    private static AgentWorkspaceData Map(DbDataReader r) => new()
    {
        WorkspaceId = r.GetString(0),
        Name = r.GetString(1),
        RootPath = r.GetString(2),
        AllowedProviders = r.IsDBNull(3) ? null : r.GetString(3),
        MaxConcurrentSessions = r.GetInt32(4),
        IsEnabled = r.GetBoolean(5),
        CreatedAt = r.GetDateTime(6)
    };

    public async Task<List<AgentWorkspaceData>> ListAsync(DbConnection conn, bool includeDisabled,
        CancellationToken ct)
    {
        var sql = $"SELECT {WorkspaceColumns} FROM owl.AgentWorkspace";
        if (!includeDisabled) sql += DbDialect.Choose(conn," WHERE IsEnabled = 1"," WHERE IsEnabled = TRUE");
        sql += " ORDER BY Name;";

        var result = new List<AgentWorkspaceData>();
        await using (var cmd = new AgentDbCommand(sql, conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) result.Add(Map(r));

        await LoadMcpIdsAsync(conn, result, ct);
        return result;
    }

    public async Task<AgentWorkspaceData?> GetByIdAsync(DbConnection conn, string workspaceId,
        CancellationToken ct)
    {
        AgentWorkspaceData? workspace;
        await using (var cmd = new AgentDbCommand(
            $"SELECT {WorkspaceColumns} FROM owl.AgentWorkspace WHERE WorkspaceId = @id;", conn))
        {
            cmd.Parameters.AddWithValue("@id", workspaceId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            workspace = await r.ReadAsync(ct) ? Map(r) : null;
        }

        if (workspace is not null) await LoadMcpIdsAsync(conn, [workspace], ct);
        return workspace;
    }

    public async Task<List<McpData>> ListMcpsAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT McpID, Name FROM owl.Mcp ORDER BY Name;", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new List<McpData>();
        while (await r.ReadAsync(ct))
            result.Add(new McpData { McpID = r.GetInt32(0), Name = r.GetString(1) });
        return result;
    }

    private static async Task LoadMcpIdsAsync(DbConnection conn,
        IReadOnlyCollection<AgentWorkspaceData> workspaces, CancellationToken ct)
    {
        if (workspaces.Count == 0) return;

        var byId = workspaces.ToDictionary(item => item.WorkspaceId, StringComparer.OrdinalIgnoreCase);
        await using var cmd = new AgentDbCommand("""
            SELECT ProjectID, McpID
            FROM owl.ProjectMCPs
            ORDER BY ProjectID, McpID;
            """, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            if (byId.TryGetValue(r.GetString(0), out var workspace))
                workspace.McpIds.Add(r.GetInt32(1));
    }

    public async Task InsertAsync(DbConnection conn, DbTransaction tx, AgentWorkspaceData workspace,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            INSERT INTO owl.AgentWorkspace
                (WorkspaceId, Name, RootPath, AllowedProviders, MaxConcurrentSessions, IsEnabled, CreatedAt)
            VALUES
                (@id, @name, @rootPath, @allowedProviders, @maxConcurrentSessions, @isEnabled, @createdAt);
            """, conn, tx);
        cmd.Parameters.Add("@id", System.Data.SqlDbType.NVarChar, 50).Value = workspace.WorkspaceId;
        cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 200).Value = workspace.Name;
        cmd.Parameters.Add("@rootPath", System.Data.SqlDbType.NVarChar, 500).Value = workspace.RootPath;
        cmd.Parameters.Add("@allowedProviders", System.Data.SqlDbType.NVarChar, 300).Value =
            (object?)workspace.AllowedProviders ?? DBNull.Value;
        cmd.Parameters.Add("@maxConcurrentSessions", System.Data.SqlDbType.Int).Value =
            workspace.MaxConcurrentSessions;
        cmd.Parameters.Add("@isEnabled", System.Data.SqlDbType.Bit).Value = workspace.IsEnabled;
        cmd.Parameters.Add("@createdAt", System.Data.SqlDbType.DateTime2).Value = workspace.CreatedAt;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> UpdateAsync(DbConnection conn, DbTransaction tx, string workspaceId,
        string name, string rootPath, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentWorkspace
            SET Name = @name,
                RootPath = @rootPath
            WHERE WorkspaceId = @id;
            """, conn, tx);
        cmd.Parameters.Add("@id", System.Data.SqlDbType.NVarChar, 50).Value = workspaceId;
        cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 200).Value = name;
        cmd.Parameters.Add("@rootPath", System.Data.SqlDbType.NVarChar, 500).Value = rootPath;
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task ReplaceMcpsAsync(DbConnection conn, DbTransaction tx, string workspaceId,
        IReadOnlyList<int> mcpIds, CancellationToken ct)
    {
        await using (var delete = new AgentDbCommand(
            "DELETE FROM owl.ProjectMCPs WHERE ProjectID = @projectId;", conn, tx))
        {
            delete.Parameters.Add("@projectId", System.Data.SqlDbType.NVarChar, 50).Value = workspaceId;
            await delete.ExecuteNonQueryAsync(ct);
        }

        if (mcpIds.Count == 0) return;

        var values = string.Join(",", mcpIds.Select((_, index) => $"(@mcp{index})"));
        await using var insert = new AgentDbCommand($"""
            INSERT INTO owl.ProjectMCPs (ProjectID, McpID)
            SELECT @projectId, requested.McpID
            FROM (VALUES {values}) requested(McpID)
            INNER JOIN owl.Mcp m ON m.McpID = requested.McpID;
            """, conn, tx);
        insert.Parameters.Add("@projectId", System.Data.SqlDbType.NVarChar, 50).Value = workspaceId;
        for (var index = 0; index < mcpIds.Count; index++)
            insert.Parameters.Add($"@mcp{index}", System.Data.SqlDbType.Int).Value = mcpIds[index];

        if (await insert.ExecuteNonQueryAsync(ct) != mcpIds.Count)
            throw new InvalidOperationException("Uno o varios MCP seleccionados no existen.");
    }

    public async Task DeleteMcpsAsync(DbConnection conn, DbTransaction tx, string workspaceId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "DELETE FROM owl.ProjectMCPs WHERE ProjectID = @projectId;", conn, tx);
        cmd.Parameters.Add("@projectId", System.Data.SqlDbType.NVarChar, 50).Value = workspaceId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> HasSessionsAsync(DbConnection conn, DbTransaction tx, string workspaceId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT CASE WHEN EXISTS (SELECT 1 FROM owl.AgentSession WHERE WorkspaceId = @id) THEN 1 ELSE 0 END;",
            conn, tx);
        cmd.Parameters.Add("@id", System.Data.SqlDbType.NVarChar, 50).Value = workspaceId;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    public async Task<bool> DeleteAsync(DbConnection conn, DbTransaction tx, string workspaceId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "DELETE FROM owl.AgentWorkspace WHERE WorkspaceId = @id;", conn, tx);
        cmd.Parameters.Add("@id", System.Data.SqlDbType.NVarChar, 50).Value = workspaceId;
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    // Sesiones que ocupan cupo del workspace: todo lo que no ha terminado.
    public async Task<int> CountActiveAsync(DbConnection conn, string workspaceId, CancellationToken ct)
    {
        var statuses = string.Join(",", ActiveStatuses);
        await using var cmd = new AgentDbCommand(
            $"SELECT COUNT(1) FROM owl.AgentSession WHERE WorkspaceId = @id AND Status IN ({statuses});",
            conn);
        cmd.Parameters.AddWithValue("@id", workspaceId);
        return (int)(await cmd.ExecuteScalarAsync(ct) ?? 0);
    }
}
