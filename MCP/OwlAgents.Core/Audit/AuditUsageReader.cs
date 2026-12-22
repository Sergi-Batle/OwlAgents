using System.Text.Json;

namespace OwlAgents.Core.Audit;

internal static class AuditUsageReader
{
    public static AuditUsage? Read(JsonElement value, Action invalid)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object) { invalid(); return null; }
        var malformed = false;
        long? Tokens(string name)
        {
            var field = AuditParser.Property(value, name);
            if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
            if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var count) && count >= 0) return count;
            malformed = true;
            return null;
        }
        var input = Tokens("input");
        var output = Tokens("output");
        var cacheRead = Tokens("cacheRead");
        var cacheWrite = Tokens("cacheWrite");
        var reasoning = Tokens("reasoning");
        var total = Tokens("totalTokens");
        decimal? cost = null;
        var costObject = AuditParser.Property(value, "cost");
        if (costObject.ValueKind == JsonValueKind.Object)
        {
            var field = AuditParser.Property(costObject, "total");
            if (field.ValueKind == JsonValueKind.Number && field.TryGetDecimal(out var amount) && amount >= 0) cost = amount;
            else if (field.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) malformed = true;
        }
        else if (costObject.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) malformed = true;
        if (malformed) invalid();
        if (input is null && output is null && cacheRead is null && cacheWrite is null &&
            reasoning is null && total is null && cost is null) return null;
        return new()
        {
            InputTokens = input, OutputTokens = output, CacheReadTokens = cacheRead, CacheWriteTokens = cacheWrite,
            ReasoningTokens = reasoning, TotalTokens = total, CostUsd = cost,
            CostRecordCount = cost is null ? 0 : 1, ReasoningRecordCount = reasoning is null ? 0 : 1
        };
    }

    // A single assistant response can generate text, reasoning and several tool events.
    // Usage belongs to that native record, never to each content block or individual tool.
    public static AuditUsage? Total(IEnumerable<AuditEvent> events)
    {
        AuditUsage? total = null;
        foreach (var e in events.Where(e => e.Usage is not null)
            .DistinctBy(e => (e.SourceFile, e.NativeId, Line: e.NativeId is null ? e.Line : 0)))
            total = Add(total, e.Usage);
        return total;
    }

    public static AuditUsage? Add(AuditUsage? left, AuditUsage? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        static long? Sum(long? a, long? b) => a is null ? b : b is null ? a : checked(a.Value + b.Value);
        return new()
        {
            RecordCount = checked(left.RecordCount + right.RecordCount),
            CostRecordCount = checked(left.CostRecordCount + right.CostRecordCount),
            ReasoningRecordCount = checked(left.ReasoningRecordCount + right.ReasoningRecordCount),
            InputTokens = Sum(left.InputTokens, right.InputTokens), OutputTokens = Sum(left.OutputTokens, right.OutputTokens),
            CacheReadTokens = Sum(left.CacheReadTokens, right.CacheReadTokens), CacheWriteTokens = Sum(left.CacheWriteTokens, right.CacheWriteTokens),
            ReasoningTokens = Sum(left.ReasoningTokens, right.ReasoningTokens), TotalTokens = Sum(left.TotalTokens, right.TotalTokens),
            CostUsd = left.CostUsd is null ? right.CostUsd : right.CostUsd is null ? left.CostUsd : left.CostUsd + right.CostUsd
        };
    }
}
