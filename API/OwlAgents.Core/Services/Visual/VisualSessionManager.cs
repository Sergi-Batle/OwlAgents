using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OwlAgents.Core.Services.Visual;

/// <summary>
/// Synthetic, in-memory domain only. Never discovers, starts, connects to or closes a browser.
/// Host registration is intentionally absent. Unknown ownership retires the view, never adopts a target.
/// </summary>
public sealed class VisualSessionManager : IVisualSessionManager
{
    private readonly object _gate = new();
    private readonly VisualSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly VisualJsonRunJournal? _journal;
    private readonly VisualSessionBroker _broker;
    private readonly Guid _serverGeneration = Guid.NewGuid();
    private readonly Dictionary<Guid, State> _runs = new();
    private readonly Dictionary<(string Owner, Guid Key), Receipt> _receipts = new();
    private long _version;

    public VisualSessionManager(VisualSessionOptions? options = null, VisualJsonRunJournal? journal = null,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? new();
        if (_options.MaxWorkers is < 1 or > 8 || _options.EventCapacity is < 4 or > 65536 ||
            _options.MaxRetainedRuns is < 1 or > 65536 ||
            _options.MaxSubscriptions is < 1 or > 4096 ||
            _options.MaxIdempotencyKeys is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(options));
        _time = timeProvider ?? TimeProvider.System;
        _journal = journal;
        _broker = new(_options.EventCapacity, _options.MaxSubscriptions, _serverGeneration);
    }

    public VisualSessionsSnapshot Snapshot(string ownerUserId)
    {
        lock (_gate)
        {
            var states = _options.EnableSyntheticMetadata && ValidOwner(ownerUserId)
                ? _runs.Values.Where(s => s.Owner == ownerUserId).OrderBy(s => s.Run.RunId).ToArray() : [];
            return new(VisualContract.Schema, _serverGeneration, _version, _options.EnableSyntheticMetadata,
                Array.AsReadOnly(states.Select(s => s.Worker).ToArray()),
                Array.AsReadOnly(states.Select(s => s.Run).ToArray()),
                Array.AsReadOnly(states.Select(s => s.Window).ToArray()),
                Array.AsReadOnly(states.Where(s => !s.Retired).Select(s => s.Tab).ToArray()));
        }
    }

    public VisualScopedSessionsSnapshot SnapshotScoped(string ownerUserId, string workspaceId)
    {
        lock (_gate)
        {
            var valid = ValidOwner(ownerUserId) && Opaque(workspaceId);
            var states = _options.EnableSyntheticMetadata && valid ? _runs.Values
                .Where(s => s.Owner == ownerUserId && s.WorkspaceId == workspaceId)
                .OrderBy(s => s.Run.RunId).ToArray() : [];
            return new(VisualContract.Schema, valid ? ownerUserId : "", valid ? workspaceId : "",
                _serverGeneration, _version, _options.EnableSyntheticMetadata,
                Array.AsReadOnly(states.Select(s => s.Worker).ToArray()),
                Array.AsReadOnly(states.Select(ProjectScopedRun).ToArray()),
                Array.AsReadOnly(states.Select(s => s.Window).ToArray()),
                Array.AsReadOnly(states.Where(s => !s.Retired).Select(s => s.Tab).ToArray()));
        }
    }

    public VisualResult<VisualScopedRunDto> GetRunScoped(string ownerUserId, string workspaceId, Guid runId)
    {
        lock (_gate)
            return _options.EnableSyntheticMetadata && ValidOwner(ownerUserId) && Opaque(workspaceId) &&
                _runs.TryGetValue(runId, out var state) && state.Owner == ownerUserId && state.WorkspaceId == workspaceId
                    ? new(200, VisualReason.None, ProjectScopedRun(state)) : new(404, VisualReason.NotFound);
    }

    public VisualResult<VisualTabDto> GetTabScoped(string ownerUserId, string workspaceId, string tabId)
    {
        lock (_gate)
        {
            var state = _options.EnableSyntheticMetadata && ValidOwner(ownerUserId) && Opaque(workspaceId)
                ? _runs.Values.FirstOrDefault(s => s.Owner == ownerUserId && s.WorkspaceId == workspaceId &&
                    !s.Retired && s.Tab.TabId == tabId) : null;
            return state is null ? new(404, VisualReason.NotFound) : new(200, VisualReason.None, state.Tab);
        }
    }

    public VisualChanges ChangesScoped(string ownerUserId, string workspaceId, long afterVersion)
    {
        lock (_gate)
            return !ValidOwner(ownerUserId) || !Opaque(workspaceId) || !_options.EnableSyntheticMetadata
                ? new(VisualContract.Schema, _serverGeneration, _version, false, Array.Empty<VisualChange>())
                : _broker.Read(ownerUserId, workspaceId, afterVersion, _version);
    }

    public VisualSessionSubscription SubscribeScoped(string ownerUserId, string workspaceId, long afterVersion = 0,
        Guid? expectedServerGeneration = null)
    {
        lock (_gate)
        {
            if (!ValidOwner(ownerUserId) || !Opaque(workspaceId))
                throw new ArgumentException("A valid authenticated owner and workspace are required.");
            if (!_options.EnableSyntheticMetadata)
                return VisualSessionSubscription.Completed(new(VisualContract.Schema, _serverGeneration, _version,
                    false, Array.Empty<VisualChange>()));
            var cursor = expectedServerGeneration is not null && expectedServerGeneration != _serverGeneration
                ? -1 : afterVersion;
            return _broker.Subscribe(ownerUserId, workspaceId, cursor, _version,
                version => ChangesScoped(ownerUserId, workspaceId, version), id => { lock (_gate) _broker.Remove(id); });
        }
    }

    public VisualResult<VisualRunDto> GetRun(string ownerUserId, Guid runId)
    {
        lock (_gate)
            return _options.EnableSyntheticMetadata && ValidOwner(ownerUserId) &&
                _runs.TryGetValue(runId, out var state) && state.Owner == ownerUserId
                    ? new(200, VisualReason.None, state.Run) : Failure(404, VisualReason.NotFound);
    }

    public VisualChanges Changes(string ownerUserId, long afterVersion)
    {
        lock (_gate)
            return !ValidOwner(ownerUserId) || !_options.EnableSyntheticMetadata
                ? new(VisualContract.Schema, _serverGeneration, _version, false, Array.Empty<VisualChange>())
                : _broker.Read(ownerUserId, null, afterVersion, _version);
    }

    /// <summary>Registration and initial cursor are atomic with mutations; call BEFORE writing SSE ready.</summary>
    public VisualSessionSubscription Subscribe(string ownerUserId, long afterVersion = 0, Guid? expectedServerGeneration = null)
    {
        lock (_gate)
        {
            if (!ValidOwner(ownerUserId)) throw new ArgumentException("A valid authenticated owner is required.");
            if (!_options.EnableSyntheticMetadata)
                return VisualSessionSubscription.Completed(new(VisualContract.Schema, _serverGeneration, _version, false,
                    Array.Empty<VisualChange>()));
            var cursor = expectedServerGeneration is not null && expectedServerGeneration != _serverGeneration
                ? -1 : afterVersion;
            return _broker.Subscribe(ownerUserId, null, cursor, _version,
                cursor => Changes(ownerUserId, cursor), id => { lock (_gate) _broker.Remove(id); });
        }
    }

    public VisualResult<VisualRunDto> CreateSyntheticRun(string ownerUserId, Guid idempotencyKey, CreateVisualRun command)
    {
        lock (_gate)
        {
            if (!_options.EnableSyntheticMetadata) return Failure(503, VisualReason.FeatureDisabled);
            if (!ValidOwner(ownerUserId) || idempotencyKey == Guid.Empty || command is null ||
                command.RunId == Guid.Empty || command.WorkerId == Guid.Empty || command.WindowId == Guid.Empty ||
                command.LeaseId == Guid.Empty || command.Generation <= 0 ||
                !Opaque(command.WorkspaceId) ||
                !Opaque(command.BrowserEpoch) || !Opaque(command.TargetId) || !Opaque(command.BrowserContextId))
                return Failure(400, VisualReason.InvalidRequest);
            if (_runs.TryGetValue(command.RunId, out var existing) && existing.Owner != ownerUserId)
                return Failure(404, VisualReason.NotFound);
            var fingerprint = Fingerprint("create", command);
            if (TryReceipt(ownerUserId, idempotencyKey, fingerprint, out var receipt)) return receipt;
            var collisions = _runs.Values.Where(s =>
                    s.Worker.WorkerId == command.WorkerId || s.Window.WindowId == command.WindowId ||
                    s.Tab.BrowserEpoch == command.BrowserEpoch || s.Tab.BrowserContextId == command.BrowserContextId ||
                    s.Run.LeaseId == command.LeaseId).ToArray();
            if (collisions.Any(s => s.Owner != ownerUserId)) return Failure(404, VisualReason.NotFound);
            if (_runs.ContainsKey(command.RunId) || collisions.Length > 0)
                return Failure(409, VisualReason.Conflict);
            // Preserved resources still reserve capacity. Closed/crashed dossiers remain bounded separately.
            if (_runs.Values.Count(s => s.Run.Status is not (VisualRunStatus.Closed or VisualRunStatus.Crashed))
                    >= _options.MaxWorkers || _runs.Count >= _options.MaxRetainedRuns ||
                _receipts.Count >= _options.MaxIdempotencyKeys)
                return Failure(429, VisualReason.CapacityReached);
            var tabId = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes(command.BrowserEpoch + ":" + command.TargetId)))[..24];
            if (_runs.Values.Any(s => s.Tab.TabId == tabId)) return Failure(409, VisualReason.Conflict);
            var now = _time.GetUtcNow();
            var state = new State(ownerUserId, command.WorkspaceId,
                new(command.WorkerId, "synthetic", "synthetic", command.BrowserEpoch, "Opening", now, 0),
                new(command.RunId, command.WorkerId, command.LeaseId, command.Generation,
                    VisualRunStatus.Opening, VisualReason.None, now, null, 0),
                new(command.WindowId, command.WorkerId, false, tabId, 0),
                new(tabId, command.RunId, command.WindowId, command.TargetId, command.BrowserContextId,
                    command.BrowserEpoch, null, VisualTabStatus.Blocked, "DENIED_CAPTURE",
                    VisualReadiness.Unknown, new(), new(), 0));
            return Commit(state, idempotencyKey, fingerprint);
        }
    }

    public VisualResult<VisualRunDto> ObserveTab(string ownerUserId, Guid idempotencyKey, ObserveVisualTab command)
    {
        lock (_gate)
        {
            if (command is null) return Failure(400, VisualReason.InvalidRequest);
            return Mutate(ownerUserId, idempotencyKey, command.RunId, "observe", command, state =>
            {
                if (IsTerminal(state.Run.Status)) return null;
                if (command.BrowserEpoch != state.Tab.BrowserEpoch)
                    return End(state, VisualRunStatus.Crashed, VisualReason.EpochChanged, retire: true);
                if (command.Generation != state.Run.Generation)
                    return End(state, VisualRunStatus.Preserved, VisualReason.GenerationMismatch, retire: true);
                if (command.LeaseId != state.Run.LeaseId)
                    return End(state, VisualRunStatus.Preserved, VisualReason.LeaseMismatch, retire: true);
                if (command.TargetId != state.Tab.TargetId || command.BrowserContextId != state.Tab.BrowserContextId)
                    return End(state, VisualRunStatus.Preserved, VisualReason.OwnershipUnverified, retire: true);
                var known = Enum.IsDefined(command.Status) && command.Status != VisualTabStatus.Closed &&
                    Enum.IsDefined(command.Readiness);
                var status = known ? command.Status : VisualTabStatus.Blocked;
                var next = state with { Tab = state.Tab with {
                    Status = status, SafeRoute = VisualSafeRoute.Classify(command.SafeRoute),
                    Readiness = known ? command.Readiness : VisualReadiness.Unknown,
                    Focus = command.Focus ?? new(), Capture = new(), StreamState = "DENIED_CAPTURE" } };
                if (status == VisualTabStatus.TwoFactor)
                    return End(next, VisualRunStatus.Preserved, VisualReason.AwaitingTwoFactor);
                if (status == VisualTabStatus.Preserved)
                    return End(next, VisualRunStatus.Preserved, VisualReason.PreservedPendingUi);
                if (!known) return End(next, VisualRunStatus.Preserved, VisualReason.UnknownState);
                return next;
            });
        }
    }

    public VisualResult<VisualRunDto> TransitionRun(string ownerUserId, Guid idempotencyKey, Guid runId,
        VisualRunStatus status, VisualCloseEvidence? closeEvidence = null)
    {
        lock (_gate)
            return Mutate(ownerUserId, idempotencyKey, runId, "transition", new { runId, status, closeEvidence }, state =>
            {
                if (IsTerminal(state.Run.Status)) return null;
                if (!Enum.IsDefined(status)) return End(state, VisualRunStatus.Preserved, VisualReason.UnknownState);
                if (status == VisualRunStatus.Open && state.Run.Status == VisualRunStatus.Opening)
                    return state with { Run = state.Run with { Status = status },
                        Worker = state.Worker with { State = "Open" } };
                if (status == VisualRunStatus.Closed)
                    return state.Run.Status == VisualRunStatus.Open && closeEvidence?.IsSafe == true &&
                        state.Tab.Status != VisualTabStatus.TwoFactor
                        ? End(state, status, VisualReason.CoverageFinal)
                        : End(state, VisualRunStatus.Preserved, VisualReason.PreservedPendingUi);
                if (status == VisualRunStatus.Preserved)
                    return End(state, status, VisualReason.PreservedPendingUi);
                return null;
            });
    }

    public VisualResult<VisualRunDto> WorkerLost(string ownerUserId, Guid idempotencyKey, Guid runId)
    {
        lock (_gate)
            return Mutate(ownerUserId, idempotencyKey, runId, "worker-lost", runId, state =>
                state.Run.Status is VisualRunStatus.Closed or VisualRunStatus.Crashed ? null :
                    End(state, VisualRunStatus.Crashed, VisualReason.WorkerGone, true));
    }

    public VisualResult<VisualRunDto> ReportTargetPresence(string ownerUserId, Guid idempotencyKey, Guid runId, bool present)
    {
        lock (_gate)
            return Mutate(ownerUserId, idempotencyKey, runId, "presence", new { runId, present }, state =>
            {
                if (IsTerminal(state.Run.Status)) return null;
                var missing = present ? 0 : state.MissingInventories + 1;
                var next = state with { MissingInventories = missing };
                return missing >= 2 ? End(next, VisualRunStatus.Closed, VisualReason.Vanished, true) : next;
            });
    }

    private VisualResult<VisualRunDto> Mutate<T>(string ownerUserId, Guid key, Guid runId, string operation,
        T command, Func<State, State?> mutate)
    {
        if (!_options.EnableSyntheticMetadata) return Failure(503, VisualReason.FeatureDisabled);
        // Authorization precedes idempotency, validation and lifecycle checks; foreign and absent are identical.
        if (!ValidOwner(ownerUserId) || !_runs.TryGetValue(runId, out var state) || state.Owner != ownerUserId)
            return Failure(404, VisualReason.NotFound);
        if (key == Guid.Empty) return Failure(400, VisualReason.InvalidRequest);
        var fingerprint = Fingerprint(operation, command);
        if (TryReceipt(ownerUserId, key, fingerprint, out var receipt)) return receipt;
        if (_receipts.Count >= _options.MaxIdempotencyKeys) return Failure(429, VisualReason.CapacityReached);
        var candidate = mutate(state);
        return candidate is null ? Failure(409, VisualReason.Conflict) : Commit(candidate, key, fingerprint);
    }

    private VisualResult<VisualRunDto> Commit(State state, Guid key, string fingerprint)
    {
        // Reserve consecutive versions in dependency order. No observer sees a partial transaction.
        var next = state with {
            Worker = state.Worker with { Version = _version + 1 },
            Run = state.Run with { Version = _version + 2 },
            Window = state.Window with { Version = _version + 3 },
            Tab = state.Tab with { Version = _version + 4 }
        };
        try { _journal?.Write(next.Run); }
        catch (IOException) { return Failure(503, VisualReason.JournalUnavailable); }
        catch (UnauthorizedAccessException) { return Failure(503, VisualReason.JournalUnavailable); }
        _runs[next.Run.RunId] = next;
        _version += 4;
        _broker.Publish(next.Owner, next.WorkspaceId, new(VisualEntityKind.Worker, next.Worker.WorkerId.ToString("N"), next.Worker.Version));
        _broker.Publish(next.Owner, next.WorkspaceId, new(VisualEntityKind.Run, next.Run.RunId.ToString("N"), next.Run.Version));
        _broker.Publish(next.Owner, next.WorkspaceId, new(VisualEntityKind.Window, next.Window.WindowId.ToString("N"), next.Window.Version));
        _broker.Publish(next.Owner, next.WorkspaceId, new(VisualEntityKind.Tab, next.Tab.TabId, next.Tab.Version));
        var result = new VisualResult<VisualRunDto>(200, VisualReason.None, next.Run);
        _receipts[(next.Owner, key)] = new(fingerprint, result);
        return result;
    }

    private State End(State state, VisualRunStatus status, VisualReason reason, bool retire = false) => state with {
        Run = state.Run with { Status = status, Reason = reason, EndedAt = _time.GetUtcNow() },
        Worker = state.Worker with { State = status.ToString() },
        Window = state.Window with { ActiveTabId = retire ? null : state.Window.ActiveTabId },
        Tab = state.Tab with { Status = reason switch {
            VisualReason.AwaitingTwoFactor => VisualTabStatus.TwoFactor,
            VisualReason.UnknownState => VisualTabStatus.Blocked,
            _ => status is VisualRunStatus.Closed or VisualRunStatus.Crashed ? VisualTabStatus.Closed : VisualTabStatus.Preserved
        }, Capture = new(), StreamState = "DENIED_CAPTURE" },
        Retired = retire
    };

    private bool TryReceipt(string ownerUserId, Guid key, string fingerprint, out VisualResult<VisualRunDto> result)
    {
        if (_receipts.TryGetValue((ownerUserId, key), out var receipt))
        {
            result = receipt.Fingerprint == fingerprint ? receipt.Result : Failure(409, VisualReason.Conflict);
            return true;
        }
        result = null!;
        return false;
    }

    private static bool IsTerminal(VisualRunStatus status) =>
        status is VisualRunStatus.Preserved or VisualRunStatus.Closed or VisualRunStatus.Crashed;
    // Exact, case-sensitive opaque identity; no normalization, GUID mapping, persistence or DTO exposure.
    private static bool ValidOwner(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 256 && !value.Any(char.IsControl);
    private static bool Opaque(string? value) => value is { Length: >= 1 and <= 96 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');
    private static string Fingerprint<T>(string operation, T command) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation + ":" + JsonSerializer.Serialize(command))));
    private static VisualResult<VisualRunDto> Failure(int status, VisualReason reason) => new(status, reason);
    private sealed record Receipt(string Fingerprint, VisualResult<VisualRunDto> Result);
    private static VisualScopedRunDto ProjectScopedRun(State state) => new(state.Run.RunId, state.Run.WorkerId,
        state.Owner, state.WorkspaceId, state.Run.LeaseId, state.Run.Generation, state.Tab.BrowserEpoch,
        state.Run.Status, state.Run.Reason, state.Run.StartedAt, state.Run.EndedAt, state.Run.Version);
    private sealed record State(string Owner, string WorkspaceId, VisualWorkerDto Worker, VisualRunDto Run, VisualWindowDto Window,
        VisualTabDto Tab, bool Retired = false, int MissingInventories = 0);
}
