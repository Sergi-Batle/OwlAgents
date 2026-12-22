using ModelContextProtocol.Protocol;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;
using System.Text.Json;
using OwlAgents.Core.Audit;

namespace OwlAgents.Mcp.Mcp;

/// <summary>
/// Every tool answers with structured content plus the same short text the <c>owlagents</c> CLI prints, so
/// a client that only reads text still sees the result without paying for the full payload twice.
/// </summary>
internal static class OwlToolResults
{
    internal const string TimestampDescription = " Timestamps are ISO 8601 UTC (Z). Convert them to the caller's time zone before reporting local clock times or dates.";
    public static CallToolResult Create(AuditSessionsResult result) => Build(result, AuditSummary.Describe(result));
    public static CallToolResult Create(AuditSessionResult result) => Build(result, AuditSummary.Describe(result));
    public static CallToolResult Create(AuditSearchResult result) => Build(result, AuditSummary.Describe(result));
    public static CallToolResult Create(AuditStatsResult result) => Build(result, AuditSummary.Describe(result));

    public static CallToolResult Create(AgentGroupResult result) =>
        Build(result, $"group {result.Group?.AgentsGroupID}: {result.Group?.Name}; created={result.Created}");

    public static CallToolResult Create(AgentGroupListResult result) =>
        Build(result, $"agent groups: {result.Count} of {result.Total}; nextOffset={result.NextOffset}");

    public static CallToolResult Create(GetAgentGroupContextRs result) =>
        Build(result, $"group {result.Group?.AgentsGroupID}; self={result.Self?.InternalSessionId}; members={result.RosterTotal}; visible={result.Roster?.Count ?? 0}");

    public static CallToolResult Create(AgentMembershipResult result) =>
        Build(result, $"session {result.Session?.InternalSessionId}: group={result.Session?.AgentsGroupID}; parent={result.Session?.ParentInternalSessionId}");

    public static CallToolResult Create(AgentProvidersResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentMachinesResult result) =>
        Build(result, OwlSummary.Describe(result) + (result.UnavailablePeers is { Count: > 0 } peers
            ? $"\nUnavailable configured machineIds: {string.Join(", ", peers)}"
            : ""));

    public static CallToolResult Create(AgentWorkspacesResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentModelsResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentListResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentSessionListResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentSessionConfigListResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentPromptListResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentPromptSaveResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentStartResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentPoolStartResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentTurnResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentOutputResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentPoolWaitResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(RegisterAgentWaitResult result) =>
        Build(result, $"durable wait {(result.Created ? "created" : "reused")}: {result.Wait?.WaitId}; status={result.Wait?.Status}");

    public static CallToolResult Create(AgentWaitResult result) =>
        Build(result, $"durable wait {result.Wait?.WaitId}: status={result.Wait?.Status}; events={result.Events?.Count ?? 0}; nextEventId={result.NextEventId}; timedOut={result.TimedOut}; retryAfterSeconds={result.RetryAfterSeconds}");

    public static CallToolResult Create(CancelAgentWaitResult result) =>
        Build(result, $"durable wait {result.Wait?.WaitId}: cancelled={result.Cancelled}; agent sessions remain untouched.");

    public static CallToolResult Create(AgentStopResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentModelChangeResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentUsageResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(ProviderQuotaResult result) =>
        Build(result, $"{result.Provider} quota: {result.Status}, {result.Window}; " +
            $"used={result.UsedPercent?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}%; " +
            $"remaining={result.RemainingPercent?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}%; " +
            $"reset={result.ResetsAt:O}; freshness={result.Freshness}");

    public static CallToolResult Create(GetProviderLimitsRs result) => Build(result,
        string.Join("\n", (result.Providers ?? []).Select(p =>
            $"{p.Provider}: {p.Status}, {p.Freshness}; " + (p.Windows is null ? "quota unavailable" :
                string.Join("; ", p.Windows.Select(w => $"{w.LimitId}/{w.Window}: {w.UsedPercent?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}%, reset {w.ResetsAt:O}"))))));

    public static CallToolResult Create(GetAgentCapacityRs result) => Build(result,
        $"capacity: {result.Count}/{result.Total} sessions; nextOffset={result.NextOffset?.ToString() ?? "none"}\n" +
        string.Join("\n", (result.Workspaces ?? []).SelectMany(g => (g.Sessions ?? []).Select(s =>
            $"{g.WorkspaceId ?? "unassigned"}/{s.InternalSessionId} {s.Provider}: context={s.Usage?.ContextPercent?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}% ({s.Usage?.Freshness ?? "unknown"}); quota={s.QuotaPressure}; {s.Advice}"))));

    public static CallToolResult Create(AgentFileChangesResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentQuestionsResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(AgentQuestionAnswerResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(McpProfileListResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(McpProfileStatusResult result) =>
        Build(result, OwlSummary.Describe(result));

    public static CallToolResult Create(McpProfileApplyResult result) =>
        Build(result, OwlSummary.Describe(result));

    private static CallToolResult Build<T>(T payload, string summary) => new()
    {
        StructuredContent = JsonSerializer.SerializeToElement(payload, Program.StructuredOutputJsonOptions),
        Content = [new TextContentBlock { Text = summary + (HasTimestamps(payload) ? TimestampDescription : "") }]
    };

    private static bool HasTimestamps<T>(T payload) => payload is
        AgentMachinesResult or AgentWorkspacesResult or AgentPromptListResult or AgentPromptSaveResult or
        AgentSessionListResult or AgentStartResult or AgentPoolStartResult or AgentTurnResult or AgentOutputResult or
        AgentPoolWaitResult or AgentStopResult or AgentModelChangeResult or AgentUsageResult or AgentFileChangesResult or
        GetProviderLimitsRs or ProviderQuotaResult or GetAgentCapacityRs or
        AuditSessionsResult or AuditSessionResult or AuditSearchResult;
}
