using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

// Acceso a owl.AgentApiClient (mig. 027). La busqueda es por HASH del token: el valor en claro nunca
// se persiste ni se compara en SQL.
public sealed class AgentApiClientDatabase
{
    private const string ClientColumns =
        "ClientId, Name, OwnerUserId, Scopes, RateLimitPerMinute, IsEnabled, CreatedAt, LastSeenAt";

    private static AgentApiClientData Map(DbDataReader r) => new()
    {
        ClientId = r.GetString(0),
        Name = r.GetString(1),
        OwnerUserId = r.GetString(2),
        Scopes = r.IsDBNull(3) ? null : r.GetString(3),
        RateLimitPerMinute = r.GetInt32(4),
        IsEnabled = r.GetBoolean(5),
        CreatedAt = r.GetDateTime(6),
        LastSeenAt = r.IsDBNull(7) ? null : r.GetDateTime(7)
    };

    public async Task<AgentApiClientData?> GetByTokenHashAsync(DbConnection conn, string tokenHash,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            DbDialect.Choose(conn, $"SELECT {ClientColumns} FROM owl.AgentApiClient WHERE TokenHash = @hash AND IsEnabled = 1;", $"SELECT {ClientColumns} FROM owl.AgentApiClient WHERE TokenHash = @hash AND IsEnabled=TRUE;"),
            conn);
        cmd.Parameters.AddWithValue("@hash", tokenHash);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Map(r) : null;
    }

    public async Task<List<AgentApiClientData>> ListAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            $"SELECT {ClientColumns} FROM owl.AgentApiClient ORDER BY Name;", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new List<AgentApiClientData>();
        while (await r.ReadAsync(ct)) result.Add(Map(r));
        return result;
    }

    public async Task UpsertAsync(DbConnection conn, DbTransaction tx, string clientId, string name,
        string ownerUserId, string tokenHash, string? scopes, int rateLimitPerMinute, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            MERGE owl.AgentApiClient AS target
            USING (SELECT @clientId AS ClientId) AS source ON target.ClientId = source.ClientId
            WHEN MATCHED THEN UPDATE SET Name = @name, OwnerUserId = @owner, TokenHash = @hash,
                                         Scopes = @scopes, RateLimitPerMinute = @rate, IsEnabled = 1
            WHEN NOT MATCHED THEN INSERT (ClientId, Name, OwnerUserId, TokenHash, Scopes, RateLimitPerMinute)
                                  VALUES (@clientId, @name, @owner, @hash, @scopes, @rate);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentApiClient(ClientId,Name,TokenHash,OwnerUserId,Scopes,RateLimitPerMinute,IsEnabled)
            VALUES(@clientId,@name,@hash,@owner,@scopes,@rate,TRUE)
            ON CONFLICT(ClientId) DO UPDATE SET Name=EXCLUDED.Name,TokenHash=EXCLUDED.TokenHash,OwnerUserId=EXCLUDED.OwnerUserId,
            Scopes=EXCLUDED.Scopes,RateLimitPerMinute=EXCLUDED.RateLimitPerMinute,IsEnabled=EXCLUDED.IsEnabled;
            """);
        cmd.Parameters.AddWithValue("@clientId", clientId);
        cmd.Parameters.AddWithValue("@name", name);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        cmd.Parameters.AddWithValue("@hash", tokenHash);
        cmd.Parameters.AddWithValue("@scopes", (object?)scopes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rate", rateLimitPerMinute);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task TouchAsync(DbConnection conn, string clientId, DateTime seenAtUtc, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(
            "UPDATE owl.AgentApiClient SET LastSeenAt = @seen WHERE ClientId = @id;", conn);
        cmd.Parameters.AddWithValue("@id", clientId);
        cmd.Parameters.AddWithValue("@seen", seenAtUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
