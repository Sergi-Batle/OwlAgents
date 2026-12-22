using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Text.Json;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

public sealed class AgentProviderLimitsDatabase
{
    public async Task PublishAsync(DbConnection conn, DbTransaction tx, IReadOnlyCollection<string> sessions,
        ProviderLimitsData observation, CancellationToken ct)
    {
        // One set-based write, bound to sessions served by the reporting runtime. Readers still
        // enforce session ownership. No account endpoint or provider process is started here.
        await using var cmd = new AgentDbCommand("""
            MERGE owl.AgentProviderLimits WITH (HOLDLOCK) AS target
            USING (SELECT s.InternalSessionId FROM owl.AgentSession s
                   INNER JOIN OPENJSON(@sessions) ids ON ids.value=s.InternalSessionId
                   WHERE s.Provider=@provider) AS source
            ON target.InternalSessionId=source.InternalSessionId
            WHEN MATCHED AND target.ObservedAt<=@at THEN
                UPDATE SET PayloadJson=@payload,ObservedAt=@at
            WHEN NOT MATCHED THEN INSERT(InternalSessionId,PayloadJson,ObservedAt)
                VALUES(source.InternalSessionId,@payload,@at);
            """, conn, tx, postgresSql: """
            INSERT INTO owl.AgentProviderLimits(InternalSessionId,PayloadJson,ObservedAt)
            SELECT s.InternalSessionId,@payload,@at FROM owl.AgentSession s
            JOIN json_array_elements_text(@sessions::json) ids(value) ON ids.value=s.InternalSessionId WHERE s.Provider=@provider
            ON CONFLICT(InternalSessionId) DO UPDATE SET PayloadJson=EXCLUDED.PayloadJson,ObservedAt=EXCLUDED.ObservedAt
            WHERE owl.AgentProviderLimits.ObservedAt<=EXCLUDED.ObservedAt;
            """);
        cmd.Parameters.AddWithValue("@sessions", JsonSerializer.Serialize(sessions.Distinct()));
        cmd.Parameters.AddWithValue("@provider", observation.Provider);
        cmd.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(observation));
        cmd.Parameters.AddWithValue("@at", observation.ObservedAt!.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Dictionary<string, ProviderLimitsData>> ListAsync(DbConnection conn, string owner,
        string? provider, string? machineId, IReadOnlyCollection<string>? sessions, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            WITH authorized AS (
                SELECT l.InternalSessionId,l.PayloadJson,s.MachineId,l.ObservedAt,s.Provider
                FROM owl.AgentProviderLimits l INNER JOIN owl.AgentSession s ON s.InternalSessionId=l.InternalSessionId
                WHERE s.OwnerUserId=@owner AND (@provider IS NULL OR s.Provider=@provider)
                    AND (@machine IS NULL OR s.MachineId=@machine)
                    AND (@sessions IS NULL OR s.InternalSessionId IN (SELECT value FROM OPENJSON(@sessions)))
            ), ranked AS (
                SELECT *,ROW_NUMBER() OVER(PARTITION BY Provider,MachineId,JSON_VALUE(PayloadJson,'$.ScopeKey')
                    ORDER BY ObservedAt DESC,InternalSessionId) ordinal FROM authorized
            )
            SELECT InternalSessionId,PayloadJson,MachineId FROM ranked
            WHERE @sessions IS NOT NULL OR ordinal=1;
            """, conn, null, postgresSql: """
            WITH authorized AS (
             SELECT l.InternalSessionId,l.PayloadJson,s.MachineId,l.ObservedAt,s.Provider
             FROM owl.AgentProviderLimits l JOIN owl.AgentSession s ON s.InternalSessionId=l.InternalSessionId
             WHERE s.OwnerUserId=@owner AND (s.Provider=@provider OR @provider IS NULL) AND (s.MachineId=@machine OR @machine IS NULL)
             AND (@sessions::text IS NULL OR s.InternalSessionId IN (SELECT value FROM json_array_elements_text(@sessions::json) ids(value)))
            ), ranked AS (
             SELECT *,row_number() OVER(PARTITION BY Provider,MachineId,PayloadJson::json->>'ScopeKey' ORDER BY ObservedAt DESC,InternalSessionId) ordinal
             FROM authorized
            )
            SELECT InternalSessionId,PayloadJson,MachineId FROM ranked WHERE @sessions::text IS NOT NULL OR ordinal=1;
            """);
        cmd.Parameters.AddWithValue("@owner", owner);
        cmd.Parameters.AddWithValue("@provider", (object?)provider ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@machine", (object?)machineId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sessions", sessions is null ? DBNull.Value : JsonSerializer.Serialize(sessions));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, ProviderLimitsData>(StringComparer.Ordinal);
        while (await r.ReadAsync(ct))
        {
            var limits = JsonSerializer.Deserialize<ProviderLimitsData>(r.GetString(1))!;
            limits.MachineId = r.GetString(2);
            result[r.GetString(0)] = limits;
        }
        return result;
    }
}
