using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace OwlAgents.Core.Audit;

public sealed record AuditFilter
{
    public string? Provider { get; init; }
    public string? Session { get; init; }
    public bool? OwlManaged { get; init; }
    public string? InternalSessionId { get; init; }
    public string? Cwd { get; init; }
    public string? Tool { get; init; }
    public string? Skill { get; init; }
    public string? Ticket { get; init; }
    public string? Text { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public bool FailuresOnly { get; init; }
    public bool IncludeRecovered { get; init; }
    public string? Confidence { get; init; }
    public int Limit { get; init; } = 100;
    public int Offset { get; init; }
    public int? MaxResponseBytes { get; init; }
    public int MaxTextLength { get; init; } = AuditService.MaximumTextLength;

    public AuditFilter Validate()
    {
        if (Provider is not null && !new[] { "claude", "codex", "pi" }.Contains(Provider, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("provider must be claude, codex or pi.");
        if (Confidence is not null && !new[] { "exact", "strong", "heuristic" }.Contains(Confidence, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("confidence must be exact, strong or heuristic.");
        if (Ticket is not null && !AuditTickets.IsValid(Ticket))
            throw new ArgumentException("ticket must be an TASK-<number> ID (e.g. TASK-909).");
        if (From > To) throw new ArgumentException("from must be <= to.");
        if (Limit is < 1 or > 1000) throw new ArgumentException("limit must be from 1 to 1000.");
        if (Offset is < 0 or > 100000) throw new ArgumentException("offset must be from 0 to 100000.");
        if (MaxResponseBytes is < AuditOptions.MinimumResponseBytes or > AuditOptions.MaximumResponseBytes)
            throw new ArgumentException($"maxResponseBytes must be from {AuditOptions.MinimumResponseBytes} to {AuditOptions.MaximumResponseBytes}.");
        if (MaxTextLength is < 0 or > AuditService.MaximumTextLength)
            throw new ArgumentException($"maxTextLength must be from 0 to {AuditService.MaximumTextLength}.");
        return this;
    }

    public static DateTimeOffset? ParseDate(string? value)
    {
        if (value is null) return null;
        if (!Regex.IsMatch(value, @"T.*(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new ArgumentException("Dates must be ISO 8601 with a timezone (e.g. 2026-10-01T00:00:00Z).");
        return date.ToUniversalTime();
    }
}

public sealed record AuditEvidence(string SourceFile, long Line, string Reason, string Excerpt);
public sealed record AuditSkillUse(string Skill, string Confidence, string Basis, AuditEvidence Evidence);
public sealed record AuditNestedTool(string Server, string Tool, string Confidence, AuditEvidence Evidence)
{
    public string FullName => $"mcp__{Server}__{Tool}";
}
public sealed record AuditDiagnostic(string Provider, string SourceFile,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? Line, string Code);
public sealed record AuditCoverage(int ScannedFiles, int DiagnosticCount, IReadOnlyList<AuditDiagnostic> Diagnostics)
{
    public bool DiagnosticsTruncated { get; init; }
}

public sealed record AuditUsage
{
    public string Source { get; init; } = "pi.transcript";
    public long RecordCount { get; init; } = 1;
    public long CostRecordCount { get; init; }
    public long ReasoningRecordCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public long? InputTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public long? OutputTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public long? CacheReadTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public long? CacheWriteTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public long? ReasoningTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public long? TotalTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public decimal? CostUsd { get; init; }
}

public sealed record AuditEvent
{
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public bool OwlManaged { get; init; }
    public string? InternalSessionId { get; init; }
    public required string Provider { get; init; }
    public required string SourceFile { get; init; }
    public long Line { get; init; }
    public string? NativeId { get; init; }
    public string? ParentId { get; init; }
    public string? Cwd { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public required string Kind { get; init; }
    public required string NativeType { get; init; }
    public string? Role { get; init; }
    public string? Tool { get; init; }
    public string? CallId { get; init; }
    public bool? IsFailure { get; init; }
    public string? FailureEvidence { get; init; }
    public bool Recovered { get; init; }
    public long? RecoveredBySeq { get; init; }
    public AuditEvidence? RecoveryEvidence { get; init; }
    public string? RecoveryConfidence { get; init; }
    public string Text { get; init; } = "";
    public bool TextTruncated { get; init; }
    public IReadOnlyList<AuditSkillUse> Skills { get; init; } = [];
    public IReadOnlyList<AuditNestedTool> NestedTools { get; init; } = [];
    public AuditUsage? Usage { get; init; }
}

public sealed record AuditSession
{
    public required string Id { get; init; }
    public string? NativeSessionId { get; init; }
    public bool OwlManaged { get; init; }
    public string? InternalSessionId { get; init; }
    public string? RootSessionId { get; init; }
    public string? ParentSessionId { get; init; }
    public required string Provider { get; init; }
    public required string SourceFile { get; init; }
    public bool Archived { get; init; }
    public string? Cwd { get; init; }
    public string? Model { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? LastEventAt { get; init; }
    public long RecordCount { get; init; }
    public int? EventCount { get; init; }
    public int? ToolCallCount { get; init; }
    public int? FailureCount { get; init; }
    public int? RecoveredFailureCount { get; init; }
    public string? Status { get; init; }
    public int? SkillAttributionCount { get; init; }
    public AuditUsage? Usage { get; init; }
}

public sealed record AuditToolCall([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? CallId,
    string Tool, string Status, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] AuditEvent? Call,
    IReadOnlyList<AuditEvent> Results)
{
    public bool ResultsPartial { get; init; }
}
public sealed record AuditSessionsResult(IReadOnlyList<AuditSession> Sessions, int Count,
    int TotalMatched, int Offset, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? NextOffset, AuditCoverage Coverage)
{
    public bool TruncatedByBytes { get; init; }
}
public sealed record AuditSearchResult(IReadOnlyList<AuditEvent> Events, int Count,
    int TotalMatched, int Offset, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? NextOffset, AuditCoverage Coverage)
{
    public bool TruncatedByBytes { get; init; }
}
public sealed record AuditSessionResult(AuditSession Session, IReadOnlyList<AuditEvent> Events,
    IReadOnlyList<AuditToolCall> ToolCalls, IReadOnlyList<AuditSkillUse> SkillUses,
    int Count, int TotalMatched, int Offset, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? NextOffset, AuditCoverage Coverage)
{
    public bool TruncatedByBytes { get; init; }
}
public sealed record AuditSkillStats(string Skill, int Exact, int Strong, int Heuristic);
public sealed record AuditTicketStats(string Ticket, long EventCount);
public sealed record AuditStatsResult(int SessionCount, long EventCount, long ToolCallCount,
    long FailureCount, long SkillAttributionCount, IReadOnlyDictionary<string, long> Providers,
    IReadOnlyDictionary<string, long> Tools, IReadOnlyList<AuditSkillStats> Skills,
    IReadOnlyList<AuditTicketStats> Tickets, AuditCoverage Coverage)
{
    public AuditUsage? Usage { get; init; }
    public long RecoveredFailureCount { get; init; }
    public long NestedToolCallCount { get; init; }
    public IReadOnlyDictionary<string, long> NestedToolCalls { get; init; } = new Dictionary<string, long>();
}
