using System.Text.Json.Serialization;

namespace OwlAgents.Core.Services.Visual;

public static class VisualContract
{
    public const string Schema = "owl.visual.sessions/v1";
}

[JsonConverter(typeof(JsonStringEnumConverter<VisualRunStatus>))]
public enum VisualRunStatus { Opening, Open, Preserved, Closed, Crashed }
[JsonConverter(typeof(JsonStringEnumConverter<VisualTabStatus>))]
public enum VisualTabStatus { Running, Idle, Blocked, TwoFactor, Preserved, Closed }
[JsonConverter(typeof(JsonStringEnumConverter<VisualReason>))]
public enum VisualReason
{
    None, FeatureDisabled, InvalidRequest, NotFound, Conflict, CapacityReached, P0NoGo,
    UnknownState, PreservedPendingUi, AwaitingTwoFactor, CoverageFinal, WorkerGone,
    EpochChanged, OwnershipUnverified, GenerationMismatch, LeaseMismatch, Vanished, JournalUnavailable
}
[JsonConverter(typeof(JsonStringEnumConverter<VisualReadiness>))]
public enum VisualReadiness { Unknown, Navigating, Ready }
[JsonConverter(typeof(JsonStringEnumConverter<VisualEntityKind>))]
public enum VisualEntityKind { Worker, Run, Window, Tab }

/// <summary>Explicitly synthetic metadata only. No option in this model enables capture or a runtime.</summary>
public sealed record VisualSessionOptions
{
    public bool EnableSyntheticMetadata { get; init; }
    public int MaxWorkers { get; init; } = 4;
    public int MaxRetainedRuns { get; init; } = 256;
    public int MaxIdempotencyKeys { get; init; } = 4096;
    public int EventCapacity { get; init; } = 256;
    public int MaxSubscriptions { get; init; } = 128;
}

public sealed record VisualCapture(bool Allowed = false, string Mode = "NONE", VisualReason Reason = VisualReason.P0NoGo);
public sealed record VisualFocus(bool? Visible = null, bool? HasFocus = null);
public sealed record VisualWorkerDto(Guid WorkerId, string RuntimeKind, string BrowserName,
    string BrowserEpoch, string State, DateTimeOffset CreatedAt, long Version);
public sealed record VisualRunDto(Guid RunId, Guid WorkerId, Guid LeaseId, long Generation, VisualRunStatus Status,
    VisualReason Reason, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, long Version);
public sealed record VisualWindowDto(Guid WindowId, Guid WorkerId, bool Composited, string? ActiveTabId, long Version);
public sealed record VisualTabDto(string TabId, Guid RunId, Guid WindowId, string TargetId,
    string BrowserContextId, string BrowserEpoch, string? SafeRoute, VisualTabStatus Status,
    string StreamState, VisualReadiness Readiness, VisualFocus Focus, VisualCapture Capture, long Version)
{
    public string Role => "OwnedRun";
}
public sealed record VisualSessionsSnapshot(string Schema, Guid ServerGeneration, long Version, bool Enabled,
    IReadOnlyList<VisualWorkerDto> Workers, IReadOnlyList<VisualRunDto> Runs,
    IReadOnlyList<VisualWindowDto> Windows, IReadOnlyList<VisualTabDto> Tabs);

// Owner is intentionally absent from commands: future adapters must derive it from authenticated identity.
public sealed record CreateVisualRun(Guid RunId, Guid WorkerId, Guid WindowId,
    string BrowserEpoch, string TargetId, string BrowserContextId, Guid LeaseId, long Generation,
    string WorkspaceId = "synthetic");
public sealed record ObserveVisualTab(Guid RunId, string BrowserEpoch, string TargetId,
    string BrowserContextId, Guid LeaseId, long Generation, VisualTabStatus Status, string? SafeRoute = null,
    VisualReadiness Readiness = VisualReadiness.Unknown, VisualFocus? Focus = null,
    bool CaptureRequested = false);
public sealed record VisualCloseEvidence(bool? CoverageFinalized = null, bool? Modal = null,
    bool? Draft = null, bool? TwoFactor = null, bool? Unload = null, bool? Unknown = null)
{
    internal bool IsSafe => CoverageFinalized == true && Modal == false && Draft == false &&
        TwoFactor == false && Unload == false && Unknown == false;
}

/// <summary>StatusCode is an adapter hint; no HTTP endpoint is installed by this domain.</summary>
public sealed record VisualResult<T>(int StatusCode, VisualReason Reason, T? Value = default)
{
    public bool IsSuccess => StatusCode == 200;
}

public sealed record VisualChange(VisualEntityKind Kind, string EntityId, long Version);
public sealed record VisualChanges(string Schema, Guid ServerGeneration, long Cursor, bool ResyncRequired,
    IReadOnlyList<VisualChange> Changes);

public interface IVisualSessionManager
{
    VisualScopedSessionsSnapshot SnapshotScoped(string ownerUserId, string workspaceId);
    VisualResult<VisualScopedRunDto> GetRunScoped(string ownerUserId, string workspaceId, Guid runId);
    VisualResult<VisualTabDto> GetTabScoped(string ownerUserId, string workspaceId, string tabId);
    VisualChanges ChangesScoped(string ownerUserId, string workspaceId, long afterVersion);
    VisualSessionSubscription SubscribeScoped(string ownerUserId, string workspaceId, long afterVersion = 0,
        Guid? expectedServerGeneration = null);
    VisualSessionsSnapshot Snapshot(string ownerUserId);
    VisualResult<VisualRunDto> GetRun(string ownerUserId, Guid runId);
    VisualChanges Changes(string ownerUserId, long afterVersion);
    VisualSessionSubscription Subscribe(string ownerUserId, long afterVersion = 0, Guid? expectedServerGeneration = null);
    VisualResult<VisualRunDto> CreateSyntheticRun(string ownerUserId, Guid idempotencyKey, CreateVisualRun command);
    VisualResult<VisualRunDto> ObserveTab(string ownerUserId, Guid idempotencyKey, ObserveVisualTab command);
    VisualResult<VisualRunDto> TransitionRun(string ownerUserId, Guid idempotencyKey, Guid runId,
        VisualRunStatus status, VisualCloseEvidence? closeEvidence = null);
    VisualResult<VisualRunDto> WorkerLost(string ownerUserId, Guid idempotencyKey, Guid runId);
    VisualResult<VisualRunDto> ReportTargetPresence(string ownerUserId, Guid idempotencyKey, Guid runId, bool present);
}

/// <summary>Authorized wire envelope. All collections are already filtered in CORE, before serialization.</summary>
public sealed record VisualScopedSessionsSnapshot(string Schema, string OwnerUserId, string WorkspaceId,
    Guid ServerGeneration, long Version, bool Enabled, IReadOnlyList<VisualWorkerDto> Workers,
    IReadOnlyList<VisualScopedRunDto> Runs, IReadOnlyList<VisualWindowDto> Windows, IReadOnlyList<VisualTabDto> Tabs);

public sealed record VisualScopedRunDto(Guid RunId, Guid WorkerId, string OwnerUserId, string WorkspaceId,
    Guid LeaseId, long Generation, string BrowserEpoch, VisualRunStatus Status, VisualReason Reason,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt, long Version)
{
    public string ReasonCode => Reason == VisualReason.AwaitingTwoFactor ? "AWAITING_2FA" : Reason.ToString();
}
