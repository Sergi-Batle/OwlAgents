using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

[DataContract]
public sealed class ProviderLimitsData
{
    [DataMember(Order = 1)] public string Provider { get; set; } = "";
    [DataMember(Order = 2)] public string? MachineId { get; set; }
    // A runtime scope identifies a shared observation, NOT an invented account identity.
    [DataMember(Order = 3)] public string? ScopeKey { get; set; }
    [DataMember(Order = 4)] public string? AccountId { get; set; }
    [DataMember(Order = 5)] public string Status { get; set; } = "unknown";
    [DataMember(Order = 6)] public string? Source { get; set; }
    [DataMember(Order = 7)] public DateTime? ObservedAt { get; set; }
    [DataMember(Order = 8)] public List<ProviderLimitWindowData>? Windows { get; set; }
    [DataMember(Order = 9)] public string Freshness => ObservedAt is not { } at ? "unknown"
        : DateTime.UtcNow - DateTime.SpecifyKind(at, DateTimeKind.Utc) > TimeSpan.FromMinutes(5)
            || Windows?.Any(w => w.ResetsAt <= DateTime.UtcNow) == true ? "stale" : "fresh";
}

[DataContract]
public sealed class ProviderLimitWindowData
{
    [DataMember(Order = 1)] public string? LimitId { get; set; }
    [DataMember(Order = 2)] public string Window { get; set; } = "";
    [DataMember(Order = 3)] public decimal? UsedPercent { get; set; }
    [DataMember(Order = 4)] public long? WindowMinutes { get; set; }
    [DataMember(Order = 5)] public DateTime? ResetsAt { get; set; }
}
