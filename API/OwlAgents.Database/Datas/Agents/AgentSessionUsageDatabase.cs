using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Text.Json;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

public sealed partial class AgentSessionAuxDatabase
{
    private const string UsageColumns = "UsageId,InternalSessionId,ProviderTurnId,Kind,InputTokens,OutputTokens,CacheReadTokens,CacheWriteTokens,ContextUsedTokens,ContextWindowTokens,ContextPercent,CostUsd,Purpose,RecordedAt,CounterKind,Source,ObservedAt,EventId,TotalTokens,ContextKind,CostCounterKind";

    // One query for a bounded page of sessions. Each nullable counter has its own snapshot
    // boundary: a context-only/partial observation must not erase a known billing counter.
    public async Task<Dictionary<string, SessionUsageData>> GetUsageSummariesAsync(DbConnection conn,
        IReadOnlyCollection<string> sessionIds, CancellationToken ct)
    {
        if (sessionIds.Count == 0) return [];
        await using var cmd = new AgentDbCommand("""
            WITH observations AS (
                SELECT u.*,ROW_NUMBER() OVER(PARTITION BY InternalSessionId
                    ORDER BY COALESCE(ObservedAt,RecordedAt) DESC,UsageId DESC) ordinal
                FROM owl.AgentSessionUsage u
                INNER JOIN OPENJSON(@sessions) ids ON u.InternalSessionId=ids.value
            ), metrics AS (
                SELECT InternalSessionId,ordinal,m.counterKind,m.metric,m.value
                FROM observations CROSS APPLY (VALUES
                    (N'input',CAST(InputTokens AS decimal(28,8)),CounterKind),
                    (N'output',CAST(OutputTokens AS decimal(28,8)),CounterKind),
                    (N'cacheRead',CAST(CacheReadTokens AS decimal(28,8)),CounterKind),
                    (N'cacheWrite',CAST(CacheWriteTokens AS decimal(28,8)),CounterKind),
                    (N'total',CAST(TotalTokens AS decimal(28,8)),CounterKind),
                    (N'cost',CAST(CostUsd AS decimal(28,8)),COALESCE(CostCounterKind,CounterKind))) m(metric,value,counterKind)
            ), boundaries AS (
                SELECT InternalSessionId,metric,MIN(ordinal) snapshotOrdinal
                FROM metrics WHERE CounterKind=N'snapshot' AND value IS NOT NULL
                GROUP BY InternalSessionId,metric
            ), totals AS (
                SELECT m.InternalSessionId,m.metric,SUM(CASE
                    WHEN m.CounterKind=N'snapshot' AND m.ordinal=b.snapshotOrdinal THEN m.value
                    WHEN m.CounterKind=N'delta' AND (b.snapshotOrdinal IS NULL OR m.ordinal<b.snapshotOrdinal) THEN m.value
                    END) value
                FROM metrics m LEFT JOIN boundaries b
                    ON m.InternalSessionId=b.InternalSessionId AND m.metric=b.metric
                GROUP BY m.InternalSessionId,m.metric
            ), pivoted AS (
                SELECT InternalSessionId,
                    CAST(MAX(CASE WHEN metric=N'input' THEN value END) AS bigint) InputTokens,
                    CAST(MAX(CASE WHEN metric=N'output' THEN value END) AS bigint) OutputTokens,
                    CAST(MAX(CASE WHEN metric=N'cacheRead' THEN value END) AS bigint) CacheReadTokens,
                    CAST(MAX(CASE WHEN metric=N'cacheWrite' THEN value END) AS bigint) CacheWriteTokens,
                    CAST(MAX(CASE WHEN metric=N'total' THEN value END) AS bigint) TotalTokens,
                    CAST(MAX(CASE WHEN metric=N'cost' THEN value END) AS decimal(18,8)) CostUsd
                FROM totals GROUP BY InternalSessionId
            )
            SELECT l.UsageId,l.InternalSessionId,NULL,N'summary',t.InputTokens,t.OutputTokens,
                t.CacheReadTokens,t.CacheWriteTokens,l.ContextUsedTokens,l.ContextWindowTokens,
                l.ContextPercent,t.CostUsd,l.Purpose,l.RecordedAt,N'snapshot',l.Source,l.ObservedAt,
                NULL,t.TotalTokens,l.ContextKind,N'snapshot'
            FROM observations l INNER JOIN pivoted t ON l.InternalSessionId=t.InternalSessionId
            WHERE l.ordinal=1;
            """, conn, null, postgresSql: """
            WITH observations AS (
                            SELECT u.*,ROW_NUMBER() OVER(PARTITION BY InternalSessionId
                                ORDER BY COALESCE(ObservedAt,RecordedAt) DESC,UsageId DESC) ordinal
                            FROM owl.AgentSessionUsage u
                            INNER JOIN json_array_elements_text(@sessions::json) ids(value) ON u.InternalSessionId=ids.value
                        ), metrics AS (
                            SELECT InternalSessionId,ordinal,m.counterKind,m.metric,m.value
                            FROM observations CROSS JOIN LATERAL (VALUES
                                ('input',CAST(InputTokens AS decimal(28,8)),CounterKind),
                                ('output',CAST(OutputTokens AS decimal(28,8)),CounterKind),
                                ('cacheRead',CAST(CacheReadTokens AS decimal(28,8)),CounterKind),
                                ('cacheWrite',CAST(CacheWriteTokens AS decimal(28,8)),CounterKind),
                                ('total',CAST(TotalTokens AS decimal(28,8)),CounterKind),
                                ('cost',CAST(CostUsd AS decimal(28,8)),COALESCE(CostCounterKind,CounterKind))) m(metric,value,counterKind)
                        ), boundaries AS (
                            SELECT InternalSessionId,metric,MIN(ordinal) snapshotOrdinal
                            FROM metrics WHERE CounterKind='snapshot' AND value IS NOT NULL
                            GROUP BY InternalSessionId,metric
                        ), totals AS (
                            SELECT m.InternalSessionId,m.metric,SUM(CASE
                                WHEN m.CounterKind='snapshot' AND m.ordinal=b.snapshotOrdinal THEN m.value
                                WHEN m.CounterKind='delta' AND (b.snapshotOrdinal IS NULL OR m.ordinal<b.snapshotOrdinal) THEN m.value
                                END) value
                            FROM metrics m LEFT JOIN boundaries b
                                ON m.InternalSessionId=b.InternalSessionId AND m.metric=b.metric
                            GROUP BY m.InternalSessionId,m.metric
                        ), pivoted AS (
                            SELECT InternalSessionId,
                                CAST(MAX(CASE WHEN metric='input' THEN value END) AS bigint) InputTokens,
                                CAST(MAX(CASE WHEN metric='output' THEN value END) AS bigint) OutputTokens,
                                CAST(MAX(CASE WHEN metric='cacheRead' THEN value END) AS bigint) CacheReadTokens,
                                CAST(MAX(CASE WHEN metric='cacheWrite' THEN value END) AS bigint) CacheWriteTokens,
                                CAST(MAX(CASE WHEN metric='total' THEN value END) AS bigint) TotalTokens,
                                CAST(MAX(CASE WHEN metric='cost' THEN value END) AS decimal(18,8)) CostUsd
                            FROM totals GROUP BY InternalSessionId
                        )
                        SELECT l.UsageId,l.InternalSessionId,NULL,'summary',t.InputTokens,t.OutputTokens,
                            t.CacheReadTokens,t.CacheWriteTokens,l.ContextUsedTokens,l.ContextWindowTokens,
                            l.ContextPercent,t.CostUsd,l.Purpose,l.RecordedAt,'snapshot',l.Source,l.ObservedAt,
                            NULL,t.TotalTokens,l.ContextKind,'snapshot'
                        FROM observations l INNER JOIN pivoted t ON l.InternalSessionId=t.InternalSessionId
                        WHERE l.ordinal=1;
            """);
        cmd.Parameters.AddWithValue("@sessions", JsonSerializer.Serialize(sessionIds.Distinct()));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, SessionUsageData>(StringComparer.Ordinal);
        while (await r.ReadAsync(ct))
        {
            var usage = MapUsage(r);
            result[usage.InternalSessionId] = usage;
        }
        return result;
    }
}
