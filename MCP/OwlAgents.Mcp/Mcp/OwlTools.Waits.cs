using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OwlAgents.Core.Models;
using OwlAgents.Mcp.Infrastructure;

namespace OwlAgents.Mcp.Mcp;

public sealed partial class OwlTools
{
    [McpServerTool(Name = "owl_agent_wait_register", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(RegisterAgentWaitResult))]
    [Description("Register or recover a durable wait for 1..16 agent turns in the SAME owner. " +
        "Call after owl_agent_start/send/pool_start with waitSeconds=0. Supply members with internalSessionId " +
        "and afterSeq=lastSeq returned by start/send, or turnRef. Use stable idempotencyKey when retrying. " +
        "Returns wait.waitId, stored in SQL: the agents keep running even when the MCP caller disconnects. " +
        "Do not retry start or send after a wait timeout; use owl_agent_wait_result.")]
    public Task<CallToolResult> RegisterAgentWait(
        [Description("One to sixteen distinct session handles and their original turn cursors. " +
            "For a pool, also pass memberId for each member.")]
        AgentWaitMemberInput[] members,
        [Description("Stable idempotency key. Repeating it with a different membership is a conflict.")]
        string? idempotencyKey = null,
        [Description("Optional pool ID from owl_agent_pool_start.")] string? poolId = null,
        [Description("Silent seconds before nonterminal inactive event. 0 disables.")] int inactivitySeconds = 0,
        [Description("Logical observation deadline in seconds (not an HTTP timeout). 0 uses backend default.")]
        int deadlineSeconds = 0,
        [Description("Diagnostic client name, e.g. chatgpt or grokbot. Never used for authorization.")]
        string? clientKind = null,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () => OwlToolResults.Create(
            await WaitsFor(machineId)
                .RegisterAsync(idempotencyKey, poolId, members, inactivitySeconds,
                    deadlineSeconds, clientKind, cancellationToken)));

    [McpServerTool(Name = "owl_agent_wait_result", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentWaitResult))]
    [Description("Recover durable wait progress, native questions, completion and all pool members by waitId. " +
        "Short HTTP call: default 15s, at most 25s; waitSeconds=0 returns immediately. " +
        "Read events after afterEventId; reuse the same cursor if the HTTP response is lost. " +
        "On timedOut, call again with nextEventId, WITHOUT restarting the agents. " +
        "For a completed member read its answer with owl_agent_output after member.anchorSeq. " +
        "A waiting_for_input event requires owl_agent_answer, never owl_agent_send. " +
        "This tool cannot wake ChatGPT or Grok Bot automatically once their turn ends.")]
    public Task<CallToolResult> GetAgentWaitResult(
        [Description("Stable waitId returned by owl_agent_wait_register.")] string waitId,
        [Description("Last event cursor acknowledged by caller (0 to read the whole retained log).")]
        long afterEventId = 0,
        [Description("Maximum events in a page (1..500).")] int maxEvents = 100,
        [Description("Short wait window, 0..25 seconds; default 15.")] int waitSeconds = 15,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () => OwlToolResults.Create(
            await WaitsFor(machineId)
                .ResultAsync(waitId, afterEventId, maxEvents, waitSeconds, cancellationToken)));

    [McpServerTool(Name = "owl_agent_wait_cancel", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(CancelAgentWaitResult))]
    [Description("Cancel only a durable OBSERVATION. Never stops an agent session; owl_agent_stop is separate.")]
    public Task<CallToolResult> CancelAgentWait(
        [Description("Durable waitId to stop observing.")] string waitId,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () => OwlToolResults.Create(
            await WaitsFor(machineId)
                .CancelAsync(waitId, cancellationToken)));
}
