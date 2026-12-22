using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Core.Services.Agents;

public static class AgentCapacityPolicy
{
    public static string ContextPressure(decimal? percent) => percent switch
    {
        null => "unknown", >= 95 => "critical", >= 85 => "high", >= 70 => "watch", _ => "normal"
    };
    public static string QuotaPressure(ProviderLimitsData? limits)
    {
        if (limits?.Freshness != "fresh") return "unknown";
        var percent = limits.Windows?.Select(w => w.UsedPercent).Max();
        return percent switch { null => "unknown", >= 95 => "critical", >= 80 => "high", _ => "normal" };
    }
    public static string Advice(SessionUsageData? usage) => usage?.Freshness != "fresh" ? "refresh-usage"
        : ContextPressure(usage.ContextPercent) switch
        {
            "critical" => "consider-new-session", "high" => "consider-compaction",
            "watch" => "monitor-context", "normal" => "context-headroom-available", _ => "context-unavailable"
        };
}
