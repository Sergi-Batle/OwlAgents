namespace OwlAgents.Core.Models;

public sealed record ProviderLimitWindowData(string? LimitId = null, string Window = "",
    decimal? UsedPercent = null, long? WindowMinutes = null, DateTime? ResetsAt = null);
public sealed record ProviderLimitsData(string Provider = "", string? MachineId = null,
    string? ScopeKey = null, string? AccountId = null, string Status = "unknown", string? Source = null,
    DateTime? ObservedAt = null, IReadOnlyList<ProviderLimitWindowData>? Windows = null, string Freshness = "unknown");
public sealed record GetProviderLimitsRs(IReadOnlyList<ProviderLimitsData>? Providers = null);
public sealed record AgentSessionCapacity(string InternalSessionId = "", string Provider = "", int? LlmTypeID = null,
    string Status = "", SessionUsageData? Usage = null, string ContextPressure = "unknown",
    string QuotaPressure = "unknown", string? LimitScopeKey = null, string Advice = "usage-unavailable");
public sealed record AgentCapacityWorkspace(string? WorkspaceId = null,
    IReadOnlyList<AgentSessionCapacity>? Sessions = null, decimal? KnownCostUsd = null, int SessionsWithKnownCost = 0);
public sealed record GetAgentCapacityRs(IReadOnlyList<AgentCapacityWorkspace>? Workspaces = null,
    IReadOnlyList<ProviderLimitsData>? ProviderLimits = null, int Total = 0, int Count = 0,
    int? NextOffset = null, bool HasMore = false, DateTime? ObservedAt = null);
