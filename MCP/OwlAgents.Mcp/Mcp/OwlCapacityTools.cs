using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OwlAgents.Core.Models;
using OwlAgents.Mcp.Infrastructure;

namespace OwlAgents.Mcp.Mcp;

public sealed partial class OwlTools
{
    [McpServerTool(Name = "owl_agent_provider_limits", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(GetProviderLimitsRs))]
    [Description("Returns account quota windows passively observed in the owner's sessions, with source, observedAt, freshness and reset. Never queries an account or starts a provider. unsupported/unknown and null mean no reliable measurement; accountId remains null when not reported. ScopeKey identifies the reporting runtime, not an account.")]
    public Task<CallToolResult> GetAgentProviderLimits(
        [Description("Optional provider key, e.g. codex.")] string? provider = null,
        [Description("Optional machine filter.")] string? machineId = null,
        CancellationToken cancellationToken = default) => McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.GetProviderLimitsAsync(provider, machineId, cancellationToken)));

    [McpServerTool(Name = "owl_agent_capacity", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(GetAgentCapacityRs))]
    [Description("Returns a bounded page of the owner's sessions grouped by workspace, with historical token/cost totals, current context, available account quota and freshness. Uses batched SQL reads, no per-session provider calls. Context thresholds 70/85/95%, quota 80/95% are advice only; never compacts or stops sessions. Page totals and costs describe only the returned sessions; use nextOffset.")]
    public Task<CallToolResult> GetAgentCapacity(
        [Description("Optional workspace filter.")] string? workspaceId = null,
        [Description("Optional machine filter.")] string? machineId = null,
        [Description("Include completed, stopped and failed sessions; includes reusable Codex Completed sessions.")] bool includeCompleted = true,
        [Description("Page size, 1..200.")] int limit = 50,
        [Description("Page offset.")] int offset = 0,
        [Description("Only sessions without a workspace. Cannot combine with workspaceId.")] bool onlyUnassigned = false,
        CancellationToken cancellationToken = default) => McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.GetCapacityAsync(workspaceId, machineId,
                includeCompleted, limit, offset, onlyUnassigned, cancellationToken)));
}
