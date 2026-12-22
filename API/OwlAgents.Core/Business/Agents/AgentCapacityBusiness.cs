using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Business.Agents;

public sealed partial class AgentSessionBusiness
{
    public async Task PublishProviderLimitsAsync(IReadOnlyCollection<string> sessionIds,
        ProviderLimitsData limits, CancellationToken ct = default)
    {
        if (sessionIds.Count == 0 || limits.ObservedAt is null || limits.Source is null) return;
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        await new AgentProviderLimitsDatabase().PublishAsync(conn, tx, sessionIds, limits, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<GetProviderLimitsRs> GetProviderLimitsAsync(string? provider, string? machineId,
        CancellationToken ct = default)
    {
        var key = Trimmed(provider) is { } requested ? _providers.Resolve(requested).Key : null;
        await using var conn = await _factory.OpenAsync(ct);
        var observed = await new AgentProviderLimitsDatabase().ListAsync(conn, CurrentOwner, key, Trimmed(machineId), null, ct);
        return new GetProviderLimitsRs { Providers = DescribeLimits(observed.Values, key, Trimmed(machineId)) };
    }

    public async Task<GetAgentCapacityRs> GetCapacityAsync(GetSessionsRq rq, CancellationToken ct = default)
    {
        var limit = rq.Limit ?? 50;
        var page = await GetSessionsAsync(new GetSessionsRq
        {
            MachineId = rq.MachineId, WorkspaceId = rq.WorkspaceId, OnlyUnassigned = rq.OnlyUnassigned,
            IncludeCompleted = rq.IncludeCompleted, Limit = limit, Offset = rq.Offset,
            IncludeContent = false, AgentsGroupID = rq.AgentsGroupID
        }, ct);
        var ids = page.Sessions.Select(s => s.InternalSessionId).ToArray();
        await using var conn = await _factory.OpenAsync(ct);
        var usage = await _aux.GetUsageSummariesAsync(conn, ids, ct);
        var limits = ids.Length == 0 ? new Dictionary<string, ProviderLimitsData>()
            : await new AgentProviderLimitsDatabase().ListAsync(conn, CurrentOwner, null, null, ids, ct);
        var groups = page.Sessions.GroupBy(s => s.WorkspaceId).Select(g => new AgentCapacityWorkspace
        {
            WorkspaceId = g.Key,
            Sessions = g.Select(s =>
            {
                var observed = usage.GetValueOrDefault(s.InternalSessionId);
                var quota = limits.GetValueOrDefault(s.InternalSessionId);
                return new AgentSessionCapacity
                {
                    InternalSessionId = s.InternalSessionId, Provider = s.Provider, LlmTypeID = s.LlmTypeID,
                    Status = s.Status.ToString(), Usage = observed,
                    ContextPressure = observed?.Freshness == "fresh"
                        ? AgentCapacityPolicy.ContextPressure(observed.ContextPercent) : "unknown",
                    QuotaPressure = AgentCapacityPolicy.QuotaPressure(quota), LimitScopeKey = quota?.ScopeKey,
                    Advice = AgentCapacityPolicy.Advice(observed)
                };
            }).ToList()
        }).ToList();
        foreach (var group in groups)
        {
            var costs = group.Sessions.Select(s => s.Usage?.CostUsd).Where(c => c.HasValue).ToArray();
            group.SessionsWithKnownCost = costs.Length;
            group.KnownCostUsd = costs.Length == 0 ? null : costs.Sum();
        }
        var count = page.Sessions.Count;
        var total = page.Total ?? count;
        return new GetAgentCapacityRs
        {
            Workspaces = groups, ProviderLimits = DescribeLimits(limits.Values, null, Trimmed(rq.MachineId)),
            Count = count, Total = total, NextOffset = rq.Offset + count < total ? rq.Offset + count : null
        };
    }

    private List<ProviderLimitsData> DescribeLimits(IEnumerable<ProviderLimitsData> observations,
        string? provider, string? machineId)
    {
        var result = observations.GroupBy(l => (l.Provider, l.MachineId, l.ScopeKey))
            .Select(g => g.OrderByDescending(l => l.ObservedAt).First()).ToList();
        foreach (var key in _providers.Providers.Select(p => p.Key).Where(k => provider is null || k == provider))
            if (!result.Any(l => l.Provider == key)) result.Add(new ProviderLimitsData
            {
                Provider = key, MachineId = machineId, Status = key == "codex" ? "unknown" : "unsupported"
            });
        return result;
    }
}
