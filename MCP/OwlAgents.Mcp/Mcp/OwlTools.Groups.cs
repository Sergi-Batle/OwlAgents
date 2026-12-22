using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OwlAgents.Core.Models;
using OwlAgents.Mcp.Infrastructure;

namespace OwlAgents.Mcp.Mcp;

// Cooperation tools share OwlTools' existing service and owner-authenticated API client.
// Session tokens are never returned by context: the runtime injects a token only into its own agent.
public sealed partial class OwlTools
{
    [McpServerTool(Name = "owl_agent_group_create", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentGroupResult))]
    [Description("Creates or reuses a named agents group within the backend owner account. Group names are unique per owner and persist across agent sessions.")]
    public Task<CallToolResult> CreateAgentGroup(
        [Description("Reusable team name within the current owner.")] string name,
        [Description("Optional group purpose.")] string? description = null,
        [Description("Message policy: group (default), tree or none.")] string? messagePolicy = null,
        [Description("Optional owner-controlled group metadata.")] Dictionary<string,string>? metadata = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.CreateGroupAsync(name, description,
                messagePolicy, metadata, cancellationToken)));

    [McpServerTool(Name = "owl_agent_groups", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentGroupListResult))]
    [Description("Lists reusable agent groups owned by this API caller, with optional name search and pagination.")]
    public Task<CallToolResult> ListAgentGroups(
        [Description("Optional literal substring of group name.")] string? nameContains = null,
        [Description("Zero-based page offset.")] int offset = 0,
        [Description("Page size 1..200.")] int limit = 50,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.ListGroupsAsync(nameContains, offset, limit, cancellationToken)));

    [McpServerTool(Name = "owl_agent_group_update", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentGroupResult))]
    [Description("Updates reusable group metadata or its messaging policy. This is owner-level administration, not an agent identity assertion.")]
    public Task<CallToolResult> UpdateAgentGroup(
        [Description("Existing agentsGroupID.")] int agentsGroupId,
        [Description("New name; omit to preserve.")] string? name = null,
        [Description("New description; omit to preserve.")] string? description = null,
        [Description("Clear description.")] bool clearDescription = false,
        [Description("Message policy: group, tree or none.")] string? messagePolicy = null,
        [Description("Replace metadata dictionary.")] Dictionary<string,string>? metadata = null,
        [Description("Clear metadata.")] bool clearMetadata = false,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.UpdateGroupAsync(agentsGroupId, name, description,
                clearDescription, messagePolicy, metadata, clearMetadata, cancellationToken)));

    [McpServerTool(Name = "owl_agent_group_context", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(GetAgentGroupContextRs))]
    [Description("Discovers members and relationships of an agents group: self, parent, children, siblings, roster/tree, roles and capabilities. Supply internalSessionId for a session view, or agentsGroupId for coordinator view. A valid sessionToken verifies self but is never exposed by this result.")]
    public Task<CallToolResult> GetAgentGroupContext(
        [Description("Optional Owl session id to view this group from.")] string? internalSessionId = null,
        [Description("Optional session credential to verify the identity of internalSessionId.")] string? sessionToken = null,
        [Description("Optional group id for coordinator view without a session.")] int? agentsGroupId = null,
        [Description("Include terminal sessions in roster.")] bool includeCompleted = true,
        [Description("Maximum roster rows (1..500).")] int maxMembers = 200,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.GetGroupContextAsync(internalSessionId, sessionToken,
                agentsGroupId, includeCompleted, maxMembers, cancellationToken)));

    [McpServerTool(Name = "owl_agent_group_membership", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentMembershipResult))]
    [Description("Owner-level operation to attach an existing session to an agents group, change its parent, role or capability tags. Group/parent constraints and cycle checks are enforced in the backend.")]
    public Task<CallToolResult> SetAgentGroupMembership(
        [Description("Target Owl internal session ID.")] string internalSessionId,
        [Description("Join this existing group (null means unchanged).")] int? agentsGroupId = null,
        [Description("Leave current group (only when detached and childless).")] bool leaveGroup = false,
        [Description("New parent session ID; empty string detaches.")] string? parentInternalSessionId = null,
        [Description("Role; empty string clears it.")] string? role = null,
        [Description("Capability tags; empty array clears.")] string[]? capabilities = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.UpdateMembershipAsync(internalSessionId, agentsGroupId,
                leaveGroup, parentInternalSessionId, role, capabilities, cancellationToken)));

    [McpServerTool(Name = "owl_agent_message_send", ReadOnly = false, Destructive = false,
        Idempotent = false, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentTurnResult))]
    [Description("Sends authenticated peer-to-peer message to another live agent in the same authorized group, or replies using a received replyHandle. Requires BOTH senderSessionId and senderToken; a session ID alone is not an identity. No automatic model reply is fabricated. Messages enqueue by default rather than interrupt an active turn.")]
    public Task<CallToolResult> SendPeerAgentMessage(
        [Description("Authenticated sender Owl session ID.")] string senderSessionId,
        [Description("Session-bound credential injected only into sender runtime.")] string senderToken,
        [Description("Body of peer message.")] string message,
        [Description("Target session ID; omit if replying by replyHandle.")] string? internalSessionId = null,
        [Description("Reply handle embedded in an incoming message.")] string? replyHandle = null,
        [Description("auto, turn, steer or followUp.")] string? kind = null,
        [Description("Stable idempotency key for message retries.")] string? idempotencyKey = null,
        [Description("Optional wait for this recipient turn, seconds. Prefer zero.")] int waitSeconds = 0,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.SendIdentifiedAsync(new AgentSendRequest
            {
                InternalSessionId = internalSessionId ?? "",
                Message = message, SenderSessionId = senderSessionId, SenderToken = senderToken,
                ReplyHandle = replyHandle, Kind = kind, IdempotencyKey = idempotencyKey,
                Wait = Wait(waitSeconds, "agent")
            }, cancellationToken: cancellationToken)));
}
