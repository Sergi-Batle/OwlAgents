namespace OwlAgents.Core.Models;

// Espejos de OwlAgents.Contracts.Agents.AgentGroupContracts / AgentMessageContracts (mig. 118). Mismos
// nombres que el backend: la minimal API los enlaza por nombre (camelCase).

public sealed record AgentsGroupData(
    int AgentsGroupID = 0,
    string OwnerUserId = "",
    string Name = "",
    string? Description = null,
    string MessagePolicy = "group",
    string? Metadata = null,
    DateTime? CreatedAt = null,
    DateTime? UpdatedAt = null,
    int SessionCount = 0,
    int ActiveSessionCount = 0);

public sealed record CreateAgentsGroupRq
{
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public string? MessagePolicy { get; init; }
    public Dictionary<string, string>? Metadata { get; init; }
}

public sealed record AgentsGroupRs(AgentsGroupData? Group = null, bool Created = false);

public sealed record UpdateAgentsGroupRq
{
    public int AgentsGroupID { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public bool ClearDescription { get; init; }
    public string? MessagePolicy { get; init; }
    public Dictionary<string, string>? Metadata { get; init; }
    public bool ClearMetadata { get; init; }
}

public sealed record GetAgentsGroupsRq
{
    public string? NameContains { get; init; }
    public int Offset { get; init; }
    public int? Limit { get; init; }
}

public sealed record GetAgentsGroupsRs(IReadOnlyList<AgentsGroupData>? Groups = null, int Total = 0);

public sealed record UpdateSessionMembershipRq
{
    public string InternalSessionId { get; init; } = "";
    public int? AgentsGroupID { get; init; }
    public bool LeaveGroup { get; init; }
    public string? ParentInternalSessionId { get; init; }
    public string? AgentRole { get; init; }
    public IReadOnlyList<string>? AgentCapabilities { get; init; }
}

public sealed record UpdateSessionMembershipRs(AgentSessionData? Session = null);

public sealed record GetAgentGroupContextRq
{
    public string? InternalSessionId { get; init; }
    public string? SessionToken { get; init; }
    public int? AgentsGroupID { get; init; }
    public bool IncludeCompleted { get; init; } = true;
    public int? MaxMembers { get; init; }
}

public sealed record AgentGroupMemberData(
    string InternalSessionId = "",
    string? ParentInternalSessionId = null,
    string? AgentRole = null,
    IReadOnlyList<string>? AgentCapabilities = null,
    string Provider = "",
    AgentSessionStatus Status = AgentSessionStatus.Unknown,
    string? Title = null,
    string? WorkspaceId = null,
    DateTime? CreatedAt = null,
    DateTime? EndedAt = null,
    long LastSeq = 0,
    int Depth = 0,
    int ChildCount = 0,
    string Relation = "member",
    bool? CanMessage = null,
    bool Reachable = false);

/// <summary>
/// Contexto de cooperacion: el grupo, la sesion vista (self) con su padre, hijos y hermanos, el
/// roster en orden de arbol y los indices rol/capacidad. Nunca trae credenciales.
/// </summary>
public sealed record GetAgentGroupContextRs(
    AgentsGroupData? Group = null,
    AgentGroupMemberData? Self = null,
    bool IdentityVerified = false,
    AgentGroupMemberData? Parent = null,
    IReadOnlyList<AgentGroupMemberData>? Children = null,
    IReadOnlyList<AgentGroupMemberData>? Siblings = null,
    IReadOnlyList<AgentGroupMemberData>? Roster = null,
    int RosterTotal = 0,
    bool RosterTruncated = false,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Roles = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Capabilities = null,
    string? MessagePolicy = null);

public sealed record SendAgentMessageRq
{
    public string? InternalSessionId { get; init; }
    public string Message { get; init; } = "";
    public string? IdempotencyKey { get; init; }
    public string? Kind { get; init; }
    public string SenderInternalSessionId { get; init; } = "";
    public string SenderToken { get; init; } = "";
    public string? ReplyHandle { get; init; }
}

public sealed record SendAgentMessageRs(
    string MessageId = "",
    string RecipientInternalSessionId = "",
    string SenderInternalSessionId = "",
    int AgentsGroupID = 0,
    string Delivery = "",
    int Hop = 0,
    int MaxHops = 0,
    string? InReplyToMessageId = null,
    string TurnRef = "",
    long RecipientLastSeq = 0,
    AgentSessionStatus RecipientStatus = AgentSessionStatus.Unknown,
    bool Created = false,
    long? RecipientBeforeSeq = null);

// ---- resultados de tool ----

public sealed record AgentGroupResult(AgentsGroupData? Group = null, bool Created = false);

public sealed record AgentGroupListResult(
    IReadOnlyList<AgentsGroupData> Groups,
    int Count,
    int Total = 0,
    int Offset = 0,
    int? NextOffset = null,
    bool HasMore = false);

public sealed record AgentMembershipResult(AgentSessionData? Session = null);
