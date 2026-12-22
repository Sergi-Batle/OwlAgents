using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

public sealed class GetProviderLimitsRs
{
    public List<ProviderLimitsData> Providers { get; set; } = [];
}

public sealed class GetAgentCapacityRs
{
    public List<AgentCapacityWorkspace> Workspaces { get; set; } = [];
    public List<ProviderLimitsData> ProviderLimits { get; set; } = [];
    public int Total { get; set; }
    public int Count { get; set; }
    public int? NextOffset { get; set; }
    public bool HasMore => NextOffset.HasValue;
    public DateTime ObservedAt { get; set; } = DateTime.UtcNow;
}

public sealed class AgentCapacityWorkspace
{
    public string? WorkspaceId { get; set; }
    public List<AgentSessionCapacity> Sessions { get; set; } = [];
    public decimal? KnownCostUsd { get; set; }
    public int SessionsWithKnownCost { get; set; }
}

public sealed class AgentSessionCapacity
{
    public string InternalSessionId { get; set; } = "";
    public string Provider { get; set; } = "";
    public int? LlmTypeID { get; set; }
    public string Status { get; set; } = "";
    public SessionUsageData? Usage { get; set; }
    public string ContextPressure { get; set; } = "unknown";
    public string QuotaPressure { get; set; } = "unknown";
    public string? LimitScopeKey { get; set; }
    public string Advice { get; set; } = "usage-unavailable";
}
