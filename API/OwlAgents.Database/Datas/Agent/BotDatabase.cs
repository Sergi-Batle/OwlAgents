using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Data;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Database.Datas.Agent;

// Las escrituras reciben la transaccion de Business. Los bots sin agente o skill siguen listados.
public sealed class BotDatabase
{
    private const string SelectColumns = """
        SELECT b.BotID, b.Name, b.AgentID, a.Name, b.BotShapeTypeID, sh.Name,
               b.SkillID, sk.Name, b.Color
        FROM owl.Bot b
        JOIN owl.BotShapeType sh ON sh.BotShapeTypeID = b.BotShapeTypeID
        LEFT JOIN owl.Agent a ON a.AgentConfigID = b.AgentID
        LEFT JOIN owl.Skill sk ON sk.SkillID = b.SkillID
        """;

    public async Task<List<BotData>> ListAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand($"{SelectColumns} ORDER BY b.Name, b.BotID;", conn);
        var list = new List<BotData>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Read(reader));
        return list;
    }

    public async Task<BotData?> GetByIdAsync(
        DbConnection conn, DbTransaction tx, int botId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand($"{SelectColumns} WHERE b.BotID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", botId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<int> InsertAsync(DbConnection conn, DbTransaction tx, string? name,
        int? agentId, int shapeId, int? skillId, string? color, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            INSERT INTO owl.Bot (Name, AgentID, BotShapeTypeID, SkillID, Color)
            VALUES (@name, @agentId, @shapeId, @skillId, @color);
            SELECT CONVERT(INT, SCOPE_IDENTITY());
            """, """
            INSERT INTO owl.Bot (Name, AgentID, BotShapeTypeID, SkillID, Color)
            VALUES (@name, @agentId, @shapeId, @skillId, @color) RETURNING BotID;
            """), conn, tx);
        AddParameters(cmd, name, agentId, shapeId, skillId, color);
        return (int)(await cmd.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("No se pudo obtener el BotID creado."));
    }

    public async Task<bool> UpdateAsync(DbConnection conn, DbTransaction tx, int botId,
        string? name, int? agentId, int shapeId, int? skillId, string? color, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.Bot
            SET Name = @name, AgentID = @agentId, BotShapeTypeID = @shapeId,
                SkillID = @skillId, Color = @color
            WHERE BotID = @id;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", botId);
        AddParameters(cmd, name, agentId, shapeId, skillId, color);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> DeleteAsync(DbConnection conn, DbTransaction tx, int botId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("DELETE FROM owl.Bot WHERE BotID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", botId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> ShapeExistsAsync(DbConnection conn, DbTransaction tx, int shapeId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT 1 FROM owl.BotShapeType WHERE BotShapeTypeID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", shapeId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<bool> SkillExistsAsync(DbConnection conn, DbTransaction tx, int skillId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("SELECT 1 FROM owl.Skill WHERE SkillID = @id;", conn, tx);
        cmd.Parameters.AddWithValue("@id", skillId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static void AddParameters(AgentDbCommand cmd, string? name, int? agentId, int shapeId,
        int? skillId, string? color)
    {
        cmd.Parameters.Add("@name", SqlDbType.NVarChar, 100).Value = (object?)name ?? DBNull.Value;
        cmd.Parameters.Add("@agentId", SqlDbType.Int).Value = (object?)agentId ?? DBNull.Value;
        cmd.Parameters.Add("@shapeId", SqlDbType.Int).Value = shapeId;
        cmd.Parameters.Add("@skillId", SqlDbType.Int).Value = (object?)skillId ?? DBNull.Value;
        cmd.Parameters.Add("@color", SqlDbType.NVarChar, 100).Value = (object?)color ?? DBNull.Value;
    }

    private static BotData Read(DbDataReader reader) => new()
    {
        BotID = reader.GetInt32(0),
        Name = reader.IsDBNull(1) ? null : reader.GetString(1),
        AgentID = reader.IsDBNull(2) ? null : reader.GetInt32(2),
        AgentName = reader.IsDBNull(3) ? null : reader.GetString(3),
        BotShapeTypeID = reader.GetInt32(4),
        ShapeName = reader.GetString(5),
        SkillID = reader.IsDBNull(6) ? null : reader.GetInt32(6),
        SkillName = reader.IsDBNull(7) ? null : reader.GetString(7),
        Color = reader.IsDBNull(8) ? null : reader.GetString(8)
    };
}
