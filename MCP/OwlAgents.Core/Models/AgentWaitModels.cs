namespace OwlAgents.Core.Models;

// Espejos ligeros de OwlAgents.Contracts.Agents. No referenciar el assembly de la API
// desde el MCP: ambos se versionan y despliegan de forma independiente.
public sealed record AgentWaitMemberInput(
    string InternalSessionId,
    string? MemberId = null,
    long? AfterSeq = null,
    string? TurnRef = null);

public sealed record RegisterAgentWaitRq(
    string? IdempotencyKey,
    string? PoolId,
    IReadOnlyList<AgentWaitMemberInput> Members,
    int? InactivitySeconds = null,
    int? DeadlineSeconds = null,
    string? ClientKind = null);

public sealed record GetAgentWaitResultRq(
    string WaitId,
    long AfterEventId = 0,
    int MaxEvents = 100);

public sealed record CancelAgentWaitRq(string WaitId);

public sealed record AgentWaitMemberData(
    string MemberId = "",
    string InternalSessionId = "",
    string? TurnRef = null,
    long AnchorSeq = 0,
    long LastObservedSeq = 0,
    bool ProgressSeen = false,
    string State = "pending",
    AgentSessionStatus? SessionStatus = null,
    IReadOnlyList<string>? WaitingQuestionIds = null,
    bool Inactive = false,
    DateTime? LastProgressAt = null,
    DateTime? ResolvedAt = null);

public sealed record AgentWaitData(
    string WaitId = "",
    string Mode = "single",
    string? PoolId = null,
    string Status = "active",
    long LastEventId = 0,
    int InactivitySeconds = 0,
    DateTime? CreatedAt = null,
    DateTime? UpdatedAt = null,
    DateTime? ExpiresAt = null,
    DateTime? CompletedAt = null,
    bool IsTerminal = false,
    bool WaitingForInput = false,
    IReadOnlyList<AgentWaitMemberData>? Members = null);

public sealed record AgentWaitEventData(
    long EventId = 0,
    string? MemberId = null,
    string? InternalSessionId = null,
    string Type = "",
    AgentSessionStatus? SessionStatus = null,
    long? SourceSeq = null,
    string? QuestionRequestId = null,
    string? Detail = null,
    DateTime? CreatedAt = null);

public sealed record RegisterAgentWaitResult(AgentWaitData? Wait = null, bool Created = false);

public sealed record AgentWaitResult(
    AgentWaitData? Wait = null,
    IReadOnlyList<AgentWaitEventData>? Events = null,
    long NextEventId = 0,
    bool HasMoreEvents = false,
    bool TimedOut = false,
    int RetryAfterSeconds = 10);

public sealed record CancelAgentWaitResult(AgentWaitData? Wait = null, bool Cancelled = false);
