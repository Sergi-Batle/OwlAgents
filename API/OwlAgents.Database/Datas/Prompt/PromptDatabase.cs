using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Prompt;

namespace OwlAgents.Database.Datas.Prompt;

// Acceso directo a owl.Prompt. Sin transaccion propia: las escrituras reciben la DbTransaction
// abierta por PromptBusiness.
public sealed class PromptDatabase
{
    public async Task<List<PromptData>> ListAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT p.PromptID, p.Name, p.Value, p.ModifiedDate
            FROM owl.Prompt p
            ORDER BY p.ModifiedDate DESC, p.PromptID DESC;
            """, conn);

        var list = new List<PromptData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new PromptData
            {
                PromptID = reader.GetInt32(0),
                Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Value = reader.GetString(2),
                ModifiedDate = reader.GetDateTime(3)
            });
        return list;
    }

    public async Task<PromptData?> GetByIdAsync(DbConnection conn, int promptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT p.PromptID, p.Name, p.Value, p.ModifiedDate
            FROM owl.Prompt p
            WHERE p.PromptID = @id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", promptId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new PromptData
        {
            PromptID = reader.GetInt32(0),
            Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
            Value = reader.GetString(2),
            ModifiedDate = reader.GetDateTime(3)
        };
    }

    public async Task<bool> ExistsAsync(DbConnection conn, DbTransaction tx, int promptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT 1 FROM owl.Prompt WHERE PromptID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", promptId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<int> InsertPromptAsync(DbConnection conn, DbTransaction tx, string name, string value, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            DbDialect.Choose(conn, "INSERT INTO owl.Prompt (Name, Value) VALUES (@name, @value); SELECT CONVERT(INT, SCOPE_IDENTITY());", "INSERT INTO owl.Prompt (Name, Value) VALUES (@name, @value) RETURNING PromptID;"), conn, tx);
        cmd.Parameters.AddWithValue("@name", (object?)NullIfEmpty(name) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@value", value);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task UpdatePromptAsync(DbConnection conn, DbTransaction tx, int promptId, string name, string value, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "UPDATE owl.Prompt SET Name = @name, Value = @value WHERE PromptID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@name", (object?)NullIfEmpty(name) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.Parameters.AddWithValue("@id", promptId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public async Task<bool> DeleteByIdAsync(DbConnection conn, DbTransaction tx, int promptId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "DELETE FROM owl.Prompt WHERE PromptID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", promptId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }
}
