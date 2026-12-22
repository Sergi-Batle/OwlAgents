using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OwlAgents.Core.Audit;
using OwlAgents.Mcp.Infrastructure;
using System.ComponentModel;

namespace OwlAgents.Mcp.Mcp;

/// <summary>String dates preserve timezone validation at the MCP boundary.</summary>
public sealed record AuditToolFilter
{
    public string? Provider { get; init; }
    public string? Session { get; init; }
    [Description("true selects transcripts launched by OwlAgents; false selects native CLI transcripts.")]
    public bool? OwlManaged { get; init; }
    [Description("OwlAgents internalSessionId linked from the managed transcript directory.")]
    public string? InternalSessionId { get; init; }
    public string? Cwd { get; init; }
    [Description("Exact wrapper tool name or heuristic Codex nested tools.mcp__server__tool call syntax, matched by short or full MCP name.")]
    public string? Tool { get; init; }
    public string? Skill { get; init; }
    [Description("TASK-<number> ticket ID, matched as a complete ID in event text (e.g. TASK-909).")]
    public string? Ticket { get; init; }
    public string? Text { get; init; }
    [Description("Inclusive ISO 8601 date with timezone, e.g. 2026-10-01T00:00:00Z.")]
    public string? From { get; init; }
    [Description("Inclusive ISO 8601 date with timezone.")]
    public string? To { get; init; }
    [Description("Only unresolved failures by default; provider errors recovered by assistant/retry success in the same turn (Pi: same branch, no intervening user) are excluded.")]
    public bool FailuresOnly { get; init; }
    [Description("Include recovered provider failures when failuresOnly=true; default false. Recovery evidence remains on events.")]
    public bool IncludeRecovered { get; init; }
    [Description("exact, strong or heuristic skill attribution.")]
    public string? Confidence { get; init; }
    public int Limit { get; init; } = 100;
    public int Offset { get; init; }
    [Description("UTF-8 response budget, 4096..host cap; default 200000 (HTTP 100000). Includes structured content and summary; follow nextOffset.")]
    public int? MaxResponseBytes { get; init; }
    [Description("Maximum event text characters, 0..16000 (default 16000); may shrink further to fit the byte budget. Matching uses full text.")]
    public int MaxTextLength { get; init; } = AuditService.MaximumTextLength;

    internal AuditFilter ToFilter() => new AuditFilter
    {
        Provider = Provider, Session = Session, Cwd = Cwd, Tool = Tool, Skill = Skill, Ticket = Ticket, Text = Text,
        OwlManaged = OwlManaged, InternalSessionId = InternalSessionId,
        From = AuditFilter.ParseDate(From), To = AuditFilter.ParseDate(To), FailuresOnly = FailuresOnly, IncludeRecovered = IncludeRecovered,
        Confidence = Confidence, Limit = Limit, Offset = Offset, MaxResponseBytes = MaxResponseBytes, MaxTextLength = MaxTextLength
    }.Validate();
}

public sealed partial class OwlTools
{
    private AuditService Audit => audit ?? new AuditService(AuditOptions.FromEnvironment());

    [McpServerTool(Name = "owl_audit_sessions", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(AuditSessionsResult))]
    [Description("Lists local Claude/Codex/Pi metadata; event filters calculate counts. Byte-bounded pages: follow nextOffset; truncatedByBytes signals the cap. No API; check coverage.")]
    public Task<CallToolResult> AuditSessions(
        [Description("Filter by provider/session, tool used, attributed skill, TASK ticket, cwd/text, dates, failuresOnly/confidence; limit/offset.")] AuditToolFilter? filter = null,
        CancellationToken cancellationToken = default) => McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await Audit.SessionsAsync(filter?.ToFilter(), cancellationToken)));

    [McpServerTool(Name = "owl_audit_session", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(AuditSessionResult))]
    [Description("Reads a local transcript page with linked calls, skills and full-session Pi token/cost totals. Follow nextOffset; tool results may be partial. Use an audit ID or unique native ID.")]
    public Task<CallToolResult> AuditSession(
        [Description("Audit artifact ID from owl_audit_sessions, or a unique native session ID.")] string session,
        [Description("Page size, 1-1000.")] int limit = 200,
        [Description("Events to skip in source order, 0-100000.")] int offset = 0,
        [Description("UTF-8 response budget, 4096..host cap; default 200000 (HTTP 100000). Follow nextOffset.")] int? maxResponseBytes = null,
        [Description("Maximum event text characters, 0..16000; may shrink further to fit the byte budget.")] int maxTextLength = AuditService.MaximumTextLength,
        CancellationToken cancellationToken = default) => McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await Audit.SessionAsync(session, limit, offset, cancellationToken, maxResponseBytes, maxTextLength)));

    [McpServerTool(Name = "owl_audit_search", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(AuditSearchResult))]
    [Description("Searches newest events in byte-bounded pages; use nextOffset. Tool matches wrapper/short/full nested MCP names (heuristic). failuresOnly excludes recovered unless includeRecovered.")]
    public Task<CallToolResult> AuditSearch(
        [Description("Filter events by tool used, attributed skill, TASK ticket, provider/session, cwd/text, ISO dates with zone, failuresOnly/confidence, limit/offset.")] AuditToolFilter? filter = null,
        CancellationToken cancellationToken = default) => McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await Audit.SearchAsync(filter?.ToFilter(), cancellationToken)));

    [McpServerTool(Name = "owl_audit_stats", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(AuditStatsResult))]
    [Description("Counts all matching events, calls, skills/tickets and Pi token/cost usage once per native record. Nested calls are heuristic; separates failures/recoveredFailureCount.")]
    public Task<CallToolResult> AuditStats(
        [Description("Filter by tool used, attributed skill, TASK ticket, provider/session, cwd/text, dates, failuresOnly/confidence. Stats cover all matches.")] AuditToolFilter? filter = null,
        CancellationToken cancellationToken = default) => McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await Audit.StatsAsync(filter?.ToFilter(), cancellationToken)));
}
