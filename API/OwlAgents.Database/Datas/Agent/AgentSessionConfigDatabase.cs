using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Database.Datas.Agent;

/// <summary>
/// Acceso a owl.AgentSessionConfig (mig. 111), los presets de arranque de sesion. Las escrituras
/// reciben la transaccion abierta por Business.
/// </summary>
public sealed class AgentSessionConfigDatabase
{
    // LEFT JOIN en los tres: Agent tiene FK con cascade y no deberia faltar, pero Prompt y
    // TicketStatus son opcionales, y TicketStatus ademas no tiene FK (es tabla de the issue tracker). Un id
    // huerfano se lista con el nombre vacio en vez de hacer desaparecer la fila.
    private const string SelectColumns = """
        SELECT sc.AgentSessionConfigID, sc.Name, sc.AgentID, a.Name, sc.PromptID, p.Name,
               sc.TicketStatusID, ts.Value, sc.IsDevSession, sc.CreateDate, sc.ModifiedDate
        FROM owl.AgentSessionConfig sc
        LEFT JOIN owl.Agent a ON a.AgentConfigID = sc.AgentID
        LEFT JOIN owl.Prompt p ON p.PromptID = sc.PromptID
        LEFT JOIN owl.TicketStatus ts ON ts.TicketStatusID = sc.TicketStatusID
        """;

    public async Task<List<AgentSessionConfigData>> ListAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            $"{SelectColumns} ORDER BY sc.Name, sc.AgentSessionConfigID;", conn);

        var list = new List<AgentSessionConfigData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Read(reader));
        return list;
    }

    public async Task<AgentSessionConfigData?> GetByIdAsync(
        DbConnection conn, int agentSessionConfigId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            $"{SelectColumns} WHERE sc.AgentSessionConfigID = @id;", conn);
        cmd.Parameters.AddWithValue("@id", agentSessionConfigId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<int> InsertAsync(
        DbConnection conn,
        DbTransaction tx,
        string name,
        int agentId,
        int? promptId,
        int? ticketStatusId,
        bool isDevSession,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            INSERT INTO owl.AgentSessionConfig (Name, AgentID, PromptID, TicketStatusID, IsDevSession)
            VALUES (@name, @agentId, @promptId, @ticketStatusId, @isDevSession);
            SELECT CONVERT(INT, SCOPE_IDENTITY());
            """, """
            INSERT INTO owl.AgentSessionConfig (Name, AgentID, PromptID, TicketStatusID, IsDevSession)
            VALUES (@name, @agentId, @promptId, @ticketStatusId, @isDevSession) RETURNING AgentSessionConfigID;
            """), conn, tx);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@agentId", agentId);
        cmd.Parameters.AddWithValue("@promptId", (object?)promptId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ticketStatusId", (object?)ticketStatusId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@isDevSession", isDevSession);
        return (int)(await cmd.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("No se pudo obtener el AgentSessionConfigID creado."));
    }

    public async Task<bool> UpdateAsync(
        DbConnection conn,
        DbTransaction tx,
        int agentSessionConfigId,
        string name,
        int agentId,
        int? promptId,
        int? ticketStatusId,
        bool? isDevSession,
        CancellationToken ct)
    {
        // PromptID y TicketStatusID se escriben tal cual, sin COALESCE: un cliente que no los mande
        // los borra, y esa es la unica forma de poder quitarlos. IsDevSession va al reves, con
        // COALESCE: solo the desktop client tiene la casilla, y guardar desde OwlDesktop no puede
        // apagar la marca sin querer.
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentSessionConfig
            SET Name = @name,
                AgentID = @agentId,
                PromptID = @promptId,
                TicketStatusID = @ticketStatusId,
                IsDevSession = COALESCE(@isDevSession, IsDevSession)
            WHERE AgentSessionConfigID = @id;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", agentSessionConfigId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@agentId", agentId);
        cmd.Parameters.AddWithValue("@promptId", (object?)promptId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ticketStatusId", (object?)ticketStatusId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@isDevSession", (object?)isDevSession ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> DeleteAsync(
        DbConnection conn, DbTransaction tx, int agentSessionConfigId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "DELETE FROM owl.AgentSessionConfig WHERE AgentSessionConfigID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", agentSessionConfigId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// owl.TicketStatus es tabla de the issue tracker y TicketStatusID no lleva FK (mig. 111): la existencia
    /// del estado la comprueba Business con esto, no el motor.
    /// </summary>
    public async Task<bool> TicketStatusExistsAsync(
        DbConnection conn, DbTransaction tx, int ticketStatusId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT 1 WHERE EXISTS (SELECT 1 FROM owl.TicketStatus WHERE TicketStatusID = @id);", conn, tx);
        cmd.Parameters.AddWithValue("@id", ticketStatusId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static AgentSessionConfigData Read(DbDataReader reader) => new()
    {
        AgentSessionConfigID = reader.GetInt32(0),
        Name = reader.GetString(1),
        AgentID = reader.GetInt32(2),
        AgentName = reader.IsDBNull(3) ? "" : reader.GetString(3),
        PromptID = reader.IsDBNull(4) ? null : reader.GetInt32(4),
        PromptName = reader.IsDBNull(5) ? null : reader.GetString(5),
        TicketStatusID = reader.IsDBNull(6) ? null : reader.GetInt32(6),
        TicketStatusName = reader.IsDBNull(7) ? null : reader.GetString(7),
        IsDevSession = reader.GetBoolean(8),
        CreateDate = reader.GetDateTime(9),
        ModifiedDate = reader.GetDateTime(10)
    };
}
