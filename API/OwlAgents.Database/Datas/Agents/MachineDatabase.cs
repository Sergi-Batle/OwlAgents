using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

// Acceso a owl.AgentMachine (PCs registradas que corren un runtime de agentes). El TokenHash (SHA-256 hex)
// solo se lee/escribe aqui; nunca sale en MachineData. Escrituras de negocio reciben la tx de
// AgentSessionBusiness; las de presencia (online/heartbeat) van en autocommit por frecuencia.
public sealed class MachineDatabase
{
    public async Task<string?> GetTokenHashAsync(DbConnection conn, string machineId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT TokenHash FROM owl.AgentMachine WHERE MachineId = @id;", conn);
        cmd.Parameters.AddWithValue("@id", machineId);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<string?> GetOwnerAsync(DbConnection conn, string machineId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "SELECT OwnerUserId FROM owl.AgentMachine WHERE MachineId = @id;", conn);
        cmd.Parameters.AddWithValue("@id", machineId);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    // Alta o re-emision de token (mismo MachineId). Idempotente respecto al MachineId.
    public async Task UpsertAsync(DbConnection conn, DbTransaction tx, string machineId,
        string ownerUserId, string displayName, string tokenHash, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentMachine
               SET OwnerUserId = @owner, DisplayName = @name, TokenHash = @hash
             WHERE MachineId = @id;
            IF @@ROWCOUNT = 0
                INSERT INTO owl.AgentMachine (MachineId, OwnerUserId, DisplayName, TokenHash)
                VALUES (@id, @owner, @name, @hash);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentMachine(MachineId,OwnerUserId,DisplayName,TokenHash) VALUES(@id,@owner,@name,@hash)
            ON CONFLICT(MachineId) DO UPDATE SET OwnerUserId=EXCLUDED.OwnerUserId,DisplayName=EXCLUDED.DisplayName,TokenHash=EXCLUDED.TokenHash;
            """);
        cmd.Parameters.AddWithValue("@id", machineId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@name", (object?)displayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@hash", tokenHash);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetPresenceAsync(DbConnection conn, string machineId, bool isOnline,
        bool runtimeAvailable, DateTime lastSeenAt, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentMachine
               SET IsOnline = @online, RuntimeAvailable = @daemon, LastSeenAt = @seen
             WHERE MachineId = @id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", machineId);
        cmd.Parameters.AddWithValue("@online", isOnline);
        cmd.Parameters.AddWithValue("@daemon", runtimeAvailable);
        cmd.Parameters.AddWithValue("@seen", lastSeenAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<MachineData>> ListAsync(DbConnection conn, string? ownerUserId, CancellationToken ct)
    {
        var sql = """
            SELECT MachineId, OwnerUserId, DisplayName, IsOnline, RuntimeAvailable, LastSeenAt, CreatedAt
            FROM owl.AgentMachine
            """;
        if (!string.IsNullOrWhiteSpace(ownerUserId)) sql += " WHERE OwnerUserId = @owner";
        sql += " ORDER BY DisplayName, MachineId;";

        await using var cmd = new AgentDbCommand(sql, conn);
        if (!string.IsNullOrWhiteSpace(ownerUserId)) cmd.Parameters.AddWithValue("@owner", ownerUserId);

        var list = new List<MachineData>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new MachineData
            {
                MachineId = r.GetString(0),
                OwnerUserId = r.GetString(1),
                DisplayName = r.IsDBNull(2) ? "" : r.GetString(2),
                IsOnline = r.GetBoolean(3),
                RuntimeAvailable = r.GetBoolean(4),
                LastSeenAt = r.IsDBNull(5) ? null : r.GetDateTime(5),
                CreatedAt = r.GetDateTime(6)
            });
        return list;
    }
}
