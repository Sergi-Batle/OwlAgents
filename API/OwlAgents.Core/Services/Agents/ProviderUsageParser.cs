using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OwlAgents.Contracts.Agents;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Core.Services.Agents;

/// <summary>Only provider-reported counters. Context and billing totals have separate semantics.</summary>
public static class ProviderUsageParser
{
    public static SessionUsageChangedEvent Pi(JsonElement data, string sessionId, string? eventId = null)
    {
        var tokens = Object(data, "tokens");
        var context = Object(data, "contextUsage");
        return new SessionUsageChangedEvent
        {
            InternalSessionId = sessionId, CounterKind = "snapshot", Kind = "session",
            Source = "pi.get_session_stats", EventId = eventId,
            ObservedAt = DateTime.UtcNow, Ts = DateTime.UtcNow,
            InputTokens = Long(tokens, "input"), OutputTokens = Long(tokens, "output"),
            CacheReadTokens = Long(tokens, "cacheRead"), CacheWriteTokens = Long(tokens, "cacheWrite"),
            TotalTokens = Long(tokens, "total"), CostUsd = Number(data, "cost"),
            ContextUsedTokens = Long(context, "tokens"), ContextWindowTokens = Long(context, "contextWindow"),
            ContextPercent = Percentage(context, "percent"), ContextKind = "provider-context"
        };
    }

    public static SessionUsageChangedEvent Codex(JsonElement parameters, string sessionId)
    {
        var usage = Object(parameters, "tokenUsage");
        var total = Object(usage, "total");
        var last = Object(usage, "last");
        var result = new SessionUsageChangedEvent
        {
            InternalSessionId = sessionId, ProviderTurnId = String(parameters, "turnId"),
            CounterKind = "snapshot", Kind = "session", Source = "codex.thread/tokenUsage/updated",
            ObservedAt = DateTime.UtcNow, Ts = DateTime.UtcNow,
            InputTokens = Long(total, "inputTokens"), OutputTokens = Long(total, "outputTokens"),
            CacheReadTokens = Long(total, "cachedInputTokens"), CacheWriteTokens = Long(total, "cacheWriteInputTokens"),
            TotalTokens = Long(total, "totalTokens"),
            // cachedInputTokens is a subset of inputTokens; reasoning is a subset of outputTokens.
            ContextUsedTokens = Long(last, "totalTokens"),
            ContextWindowTokens = Long(usage, "modelContextWindow"), ContextKind = "last-model-response"
        };
        result.EventId = Fingerprint(JsonSerializer.SerializeToElement(new
        {
            result.ProviderTurnId, result.InputTokens, result.OutputTokens, result.CacheReadTokens,
            result.CacheWriteTokens, result.TotalTokens, result.ContextUsedTokens, result.ContextWindowTokens
        }));
        return result;
    }

    public static (long? Used, long? Window, decimal? Percent) ClaudeContext(JsonElement root)
    {
        var context = Object(root, "context_window");
        var current = Object(context, "current_usage");
        var input = Long(current, "input_tokens");
        var read = Long(current, "cache_read_input_tokens");
        var write = Long(current, "cache_creation_input_tokens");
        // Do not use result.usage: it can aggregate multiple model requests/subagents.
        long? used = input.HasValue && read.HasValue && write.HasValue ? input + read + write : null;
        return (used ?? Long(context, "used") ?? Long(context, "used_tokens"),
            Long(context, "context_window_size") ?? Long(context, "limit") ?? Long(context, "limit_tokens"),
            Percentage(context, "used_percentage"));
    }

    public static ProviderLimitsData CodexLimits(JsonElement parameters, string runtimeScope)
    {
        var result = new ProviderLimitsData
        {
            Provider = "codex", ScopeKey = runtimeScope, Source = "codex.account/rateLimits/updated",
            ObservedAt = DateTime.UtcNow
        };
        var buckets = Object(parameters, "rateLimitsByLimitId");
        var limits = buckets.ValueKind == JsonValueKind.Object
            ? buckets.EnumerateObject().Select(p => (Id: (string?)p.Name, Data: p.Value))
            : [(Id: (string?)null, Data: Object(parameters, "rateLimits"))];
        var windows = new List<ProviderLimitWindowData>();
        foreach (var bucket in limits)
        foreach (var name in new[] { "primary", "secondary" })
        {
            var window = Object(bucket.Data, name);
            if (window.ValueKind != JsonValueKind.Object) continue;
            var epoch = Long(window, "resetsAt");
            windows.Add(new ProviderLimitWindowData
            {
                LimitId = String(bucket.Data, "limitId") ?? bucket.Id, Window = name,
                UsedPercent = Percentage(window, "usedPercent"), WindowMinutes = Long(window, "windowDurationMins"),
                ResetsAt = epoch is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(epoch.Value).UtcDateTime : null
            });
        }
        result.Windows = windows.Count == 0 ? null : windows;
        result.Status = windows.Any(w => w.UsedPercent.HasValue) ? "available" : "unknown";
        return result;
    }

    internal static JsonElement Object(JsonElement root, string key)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.Object ? value : default;
    internal static string? String(JsonElement root, string key)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static long? Long(JsonElement root, string key)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n >= 0 ? n : null;
    internal static decimal? Number(JsonElement root, string key)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var n) && n >= 0 ? n : null;
    internal static decimal? Percentage(JsonElement root, string key)
        => Number(root, key) is { } n && n <= 100 ? n : null;
    internal static string Fingerprint(JsonElement value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText())));
}
