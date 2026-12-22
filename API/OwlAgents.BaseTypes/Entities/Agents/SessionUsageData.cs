using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

/// <summary>Snapshot provider-reported de tokens, contexto y coste. CostUsd nunca se estima.</summary>
[DataContract]
public sealed class SessionUsageData
{
    [DataMember(Order = 1)] public long UsageId { get; set; }
    [DataMember(Order = 2)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string? ProviderTurnId { get; set; }
    [DataMember(Order = 4)] public string Kind { get; set; } = "turn";
    [DataMember(Order = 5)] public long? InputTokens { get; set; }
    [DataMember(Order = 6)] public long? OutputTokens { get; set; }
    [DataMember(Order = 7)] public long? CacheReadTokens { get; set; }
    [DataMember(Order = 8)] public long? CacheWriteTokens { get; set; }
    [DataMember(Order = 9)] public long? ContextUsedTokens { get; set; }
    [DataMember(Order = 10)] public long? ContextWindowTokens { get; set; }
    [DataMember(Order = 11)] public decimal? ContextPercent { get; set; }
    [DataMember(Order = 12)] public decimal? CostUsd { get; set; }
    [DataMember(Order = 13)] public string? Purpose { get; set; }
    [DataMember(Order = 14)] public DateTime RecordedAt { get; set; }
    // Historical rows are deltas. A snapshot replaces earlier counters, never adds to them.
    [DataMember(Order = 15)] public string CounterKind { get; set; } = "delta";
    [DataMember(Order = 16)] public string? Source { get; set; }
    [DataMember(Order = 17)] public DateTime? ObservedAt { get; set; }
    [DataMember(Order = 18)] public string? EventId { get; set; }
    [DataMember(Order = 19)] public long? TotalTokens { get; set; }
    [DataMember(Order = 20)] public string? ContextKind { get; set; }
    [DataMember(Order = 21)] public string Freshness => ObservedAt is not { } at ? "unknown"
        : DateTime.UtcNow - DateTime.SpecifyKind(at, DateTimeKind.Utc) <= TimeSpan.FromMinutes(5) ? "fresh" : "stale";
    [IgnoreDataMember, System.Text.Json.Serialization.JsonIgnore] public bool IsReplay { get; set; }
    [DataMember(Order = 22)] public string? CostCounterKind { get; set; }
}
