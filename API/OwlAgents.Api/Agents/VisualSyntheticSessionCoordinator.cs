using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.Api.Agents;

public sealed record VisualSyntheticCoordinatorOptions
{
    public bool EnableFixtureOnly { get; init; }
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxRetainedRuns { get; init; } = 16;
}

// Deliberately NOT VisualCapture/VisualSocketPermission. This receipt grants no production permission.
public sealed record VisualSyntheticCorrelation(string OwnerUserId, string WorkspaceId, Guid RunId,
    Guid LeaseId, long Generation, string BrowserEpoch, string TargetId, string TabId,
    Guid CoreServerGeneration, bool CoreCaptureAllowed, bool SyntheticFixtureFramesAllowed);

public sealed class VisualSyntheticLease
{
    public VisualSyntheticCorrelation Correlation { get; }
    public DateTimeOffset ExpiresAt { get; }
    [JsonIgnore] public string Token { get; }
    internal VisualSyntheticLease(VisualSyntheticCorrelation correlation, DateTimeOffset expires, string token)
        => (Correlation, ExpiresAt, Token) = (correlation, expires, token);
    public override string ToString() => "Synthetic fixture lease (secret omitted)";
}

// In-process capability: never constructed from JSON, never transferable to another coordinator.
public sealed class VisualSyntheticProducer
{
    internal Guid Capability { get; } = Guid.NewGuid();
    internal VisualSyntheticProducer() { }
    public override string ToString() => "Synthetic fixture producer";
}

public sealed record VisualSyntheticResult<T>(int StatusCode, T? Value = default) where T : class
{
    public bool IsSuccess => StatusCode == 200;
}

/// <summary>
/// EXECUTABLE DESIGN SEAM ONLY. Explicit opt-in synthetic host authority, not a production adapter.
/// No DI/endpoint registration, discovery, runtime, journal, input, OS calls or production capture.
/// All ingress/lifecycle operations must pass through this instance; existing ingest does NOT do so.
/// The host must keep manager/broker exclusive and call Sweep periodically (no hosted service here).
/// </summary>
public sealed class VisualSyntheticSessionCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly VisualSessionManager _core;
    private readonly SyntheticVisualSocketBroker _broker;
    private readonly VisualSyntheticCoordinatorOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<string, string, bool> _hostGrant;
    private readonly bool _enabled;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _disposed;

    public VisualSyntheticSessionCoordinator(VisualSessionManager core, SyntheticVisualSocketBroker broker,
        IHostEnvironment environment, Func<string, string, bool> hostGrant,
        VisualSyntheticCoordinatorOptions? options = null, TimeProvider? time = null)
    {
        _core = core; _broker = broker; _hostGrant = hostGrant;
        _options = options ?? new(); _time = time ?? TimeProvider.System;
        if (_options.HeartbeatTimeout <= TimeSpan.Zero || _options.HeartbeatTimeout > TimeSpan.FromSeconds(5) ||
            _options.MaxRetainedRuns is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(options));
        _enabled = _options.EnableFixtureOnly && environment.EnvironmentName == "VisualSocketSynthetic" && broker.Enabled;
    }

    /// <summary>HOST ONLY, never map as HTTP issuance. Identity comes from authenticated caller + host grant.</summary>
    public VisualSyntheticResult<VisualSyntheticLease> ProvisionFixture(IAgentCallerContext caller,
        CreateVisualRun command, TimeSpan ttl, bool allowSyntheticFrames = false)
    {
        lock (_gate)
        {
            if (command is null || !Authorized(caller, command.WorkspaceId) || ttl <= TimeSpan.Zero ||
                ttl > TimeSpan.FromMinutes(5) || _entries.Count >= _options.MaxRetainedRuns ||
                _entries.ContainsKey(command.RunId)) return Missing<VisualSyntheticLease>();
            var identity = new VisualSocketIdentity(caller.OwnerUserId, command.WorkspaceId,
                command.RunId.ToString("D"), command.BrowserEpoch, command.TargetId);
            if (!identity.Valid || command.RunId == Guid.Empty || command.WorkerId == Guid.Empty ||
                command.WindowId == Guid.Empty || command.LeaseId == Guid.Empty || command.Generation <= 0 ||
                !VisualSocketIdentity.Opaque(command.BrowserContextId)) return Missing<VisualSyntheticLease>();
            var snapshot = _core.SnapshotScoped(identity.OwnerUserId, identity.WorkspaceId);
            // NEVER attach an already existing CORE dossier, even if all IDs match.
            if (!snapshot.Enabled || _core.GetRun(identity.OwnerUserId, command.RunId).IsSuccess)
                return Missing<VisualSyntheticLease>();
            SyntheticVisualSocketBroker.Run? transport = null;
            try
            {
                // Reserve a private broker slot with its own consumed token. The fixture token below
                // cannot authenticate against the old WS ingest. Permission stays all-false until Accept.
                var brokerToken = _broker.Provision(identity, ttl);
                using var hello = JsonSerializer.SerializeToDocument(new { op = "hello", token = brokerToken,
                    runId = identity.RunId, browserEpoch = identity.BrowserEpoch, targetId = identity.TargetId });
                transport = _broker.Authenticate(identity.OwnerUserId, identity.WorkspaceId, hello.RootElement);
                if (transport is null) return Missing<VisualSyntheticLease>();
                var created = _core.CreateSyntheticRun(identity.OwnerUserId, Guid.NewGuid(), command);
                if (!created.IsSuccess) { _broker.Disconnect(transport); return Missing<VisualSyntheticLease>(); }
                var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                var entry = new Entry(identity, command, snapshot.ServerGeneration, transport,
                    SHA256.HashData(Encoding.ASCII.GetBytes(token)), _time.GetUtcNow() + ttl,
                    _time.GetTimestamp(), ttl, allowSyntheticFrames);
                _entries.Add(command.RunId, entry);
                return new(200, new(Correlation(entry), entry.Expires, token));
            }
            catch (InvalidOperationException)
            {
                if (transport is not null) _broker.Disconnect(transport);
                return Missing<VisualSyntheticLease>();
            }
        }
    }

    public VisualSyntheticResult<VisualSyntheticProducer> AcceptFixtureProducer(IAgentCallerContext caller,
        string workspace, Guid runId, Guid leaseId, long generation, string token)
    {
        lock (_gate)
        {
            if (!TryEntry(caller, workspace, runId, out var e) || e.Producer is not null ||
                e.Command.LeaseId != leaseId || e.Command.Generation != generation ||
                token is not { Length: 64 } || !token.All(char.IsAsciiHexDigitLower) ||
                !CryptographicOperations.FixedTimeEquals(e.Digest, SHA256.HashData(Encoding.ASCII.GetBytes(token))))
                return Missing<VisualSyntheticProducer>();
            CryptographicOperations.ZeroMemory(e.Digest);
            if (!_core.TransitionRun(e.Identity.OwnerUserId, Guid.NewGuid(), runId, VisualRunStatus.Open).IsSuccess)
            { Retire(e); return Missing<VisualSyntheticProducer>(); }
            e.Producer = new(); e.LastHeartbeat = _time.GetTimestamp();
            _broker.SetPermission(e.Identity, new(true, e.AllowFrames, true));
            return new(200, e.Producer);
        }
    }

    /// <summary>Correlation is identity validation only. CORE capture=false is reported, never upgraded.</summary>
    public VisualSyntheticResult<VisualSyntheticCorrelation> Correlate(IAgentCallerContext caller,
        string workspace, Guid runId, string browserEpoch, string targetId, string tabId)
    {
        lock (_gate)
        {
            if (!TryEntry(caller, workspace, runId, out var e) || e.Identity.BrowserEpoch != browserEpoch ||
                e.Identity.TargetId != targetId || e.Identity.TabId != tabId) return Missing<VisualSyntheticCorrelation>();
            return new(200, Correlation(e));
        }
    }

    public bool ObserveFixtureProducer(VisualSyntheticProducer producer, ObserveVisualTab observation,
        bool fixtureComposited = false)
    {
        lock (_gate)
        {
            if (!TryProducer(producer, out var e) || observation is null) return false;
            if (observation.RunId != e.Command.RunId) { Retire(e); return false; }
            var result = _core.ObserveTab(e.Identity.OwnerUserId, Guid.NewGuid(), observation);
            // CORE is allowed only to restrict lifecycle; CaptureRequested is never read as authority.
            if (!result.IsSuccess || observation.BrowserEpoch != e.Identity.BrowserEpoch ||
                observation.TargetId != e.Identity.TargetId || observation.BrowserContextId != e.Command.BrowserContextId ||
                observation.LeaseId != e.Command.LeaseId || observation.Generation != e.Command.Generation ||
                result.Value?.Status != VisualRunStatus.Open)
            { Retire(e); return false; }
            using var state = JsonSerializer.SerializeToDocument(new { op = "state", status = observation.Status.ToString(),
                ready = observation.Readiness == VisualReadiness.Ready, visible = observation.Focus?.Visible == true,
                focused = observation.Focus?.HasFocus == true, composited = fixtureComposited });
            if (!_broker.Observe(e.Transport, state.RootElement)) { Retire(e); return false; }
            return true;
        }
    }

    // Heartbeats cannot renew the absolute lease or revive a timed-out/retired run. Sequence anti-replay.
    public bool HeartbeatFixtureProducer(VisualSyntheticProducer producer, long sequence)
    {
        lock (_gate)
        {
            if (!TryProducer(producer, out var e) || sequence <= e.HeartbeatSequence) return false;
            e.HeartbeatSequence = sequence; e.LastHeartbeat = _time.GetTimestamp(); return true;
        }
    }

    public Task SendFixtureDemandAsync(VisualSyntheticProducer producer, WebSocket socket, CancellationToken ct)
    {
        lock (_gate)
            return TryProducer(producer, out var e)
                ? _broker.SendProducerControl(e.Transport, socket, () => Live(e), ct) ?? Task.CompletedTask
                : Task.CompletedTask;
    }

    public bool PublishFixtureFrame(VisualSyntheticProducer producer, byte[] frame)
    {
        lock (_gate) return frame is { Length: <= SocketWire.MaxFrameBytes } && TryProducer(producer, out var e) &&
            _broker.Publish(e.Transport, (byte[])frame.Clone());
    }

    public void DisconnectFixtureProducer(VisualSyntheticProducer producer)
    {
        lock (_gate)
        {
            var e = _entries.Values.FirstOrDefault(e => ReferenceEquals(e.Producer, producer));
            if (e is not null && !e.Retired) Retire(e, crashed: true);
        }
    }

    public bool RevokeFixture(IAgentCallerContext caller, string workspace, Guid runId)
    {
        lock (_gate)
        {
            if (!TryEntry(caller, workspace, runId, out var e)) return false;
            Retire(e); return true;
        }
    }

    /// <summary>Host schedules this explicitly. No background service or product registration is installed.</summary>
    public void Sweep()
    {
        lock (_gate) foreach (var e in _entries.Values) _ = Live(e);
    }

    private bool Authorized(IAgentCallerContext caller, string workspace) => !_disposed && _enabled &&
        caller is not null && caller.IsAuthenticated && !string.IsNullOrEmpty(caller.ClientId) &&
        VisualSocketIdentity.Opaque(caller.OwnerUserId) && VisualSocketIdentity.Opaque(workspace) &&
        _hostGrant(caller.OwnerUserId, workspace);

    private bool TryEntry(IAgentCallerContext caller, string workspace, Guid runId, out Entry entry)
    {
        entry = null!;
        if (!Authorized(caller, workspace) || !_entries.TryGetValue(runId, out var e) ||
            e.Identity.OwnerUserId != caller.OwnerUserId || e.Identity.WorkspaceId != workspace || !Live(e)) return false;
        entry = e; return true;
    }

    private bool TryProducer(VisualSyntheticProducer producer, out Entry entry)
    {
        entry = _entries.Values.FirstOrDefault(e => producer is not null && ReferenceEquals(e.Producer, producer))!;
        return entry is not null && Live(entry);
    }

    private bool Live(Entry e)
    {
        if (e.Retired) return false;
        if (_disposed || !_hostGrant(e.Identity.OwnerUserId, e.Identity.WorkspaceId) ||
            _time.GetUtcNow() >= e.Expires || _time.GetElapsedTime(e.Started) >= e.Ttl)
        { Retire(e); return false; }
        if (_time.GetElapsedTime(e.LastHeartbeat) >= _options.HeartbeatTimeout)
        { Retire(e, crashed: true); return false; }
        var s = _core.SnapshotScoped(e.Identity.OwnerUserId, e.Identity.WorkspaceId);
        var run = s.Runs.SingleOrDefault(r => r.RunId == e.Command.RunId);
        var tab = s.Tabs.SingleOrDefault(t => t.RunId == e.Command.RunId);
        if (!s.Enabled || s.ServerGeneration != e.ServerGeneration || run is null || tab is null ||
            run.LeaseId != e.Command.LeaseId || run.Generation != e.Command.Generation ||
            run.BrowserEpoch != e.Identity.BrowserEpoch || run.OwnerUserId != e.Identity.OwnerUserId ||
            run.WorkspaceId != e.Identity.WorkspaceId || run.Status is not (VisualRunStatus.Opening or VisualRunStatus.Open) ||
            tab.TabId != e.Identity.TabId || tab.TargetId != e.Identity.TargetId || tab.BrowserEpoch != e.Identity.BrowserEpoch ||
            tab.BrowserContextId != e.Command.BrowserContextId || tab.Capture.Allowed || tab.Capture.Mode != "NONE" ||
            !_broker.CanContinue(e.Transport))
        { Retire(e); return false; }
        return true;
    }

    private void Retire(Entry e, bool crashed = false)
    {
        if (e.Retired) return;
        e.Retired = true;
        CryptographicOperations.ZeroMemory(e.Digest);
        // Denial/flush happens BEFORE CORE lifecycle propagation. No later send may start.
        _broker.Disconnect(e.Transport);
        if (crashed) _core.WorkerLost(e.Identity.OwnerUserId, Guid.NewGuid(), e.Command.RunId);
        else _core.TransitionRun(e.Identity.OwnerUserId, Guid.NewGuid(), e.Command.RunId, VisualRunStatus.Preserved);
    }

    private VisualSyntheticCorrelation Correlation(Entry e) => new(e.Identity.OwnerUserId, e.Identity.WorkspaceId,
        e.Command.RunId, e.Command.LeaseId, e.Command.Generation, e.Identity.BrowserEpoch, e.Identity.TargetId,
        e.Identity.TabId, e.ServerGeneration, false, e.AllowFrames && e.Producer is not null && !e.Retired);
    private static VisualSyntheticResult<T> Missing<T>() where T : class => new(404);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var e in _entries.Values) Retire(e);
        }
    }

    private sealed class Entry(VisualSocketIdentity identity, CreateVisualRun command, Guid serverGeneration,
        SyntheticVisualSocketBroker.Run transport, byte[] digest, DateTimeOffset expires, long started,
        TimeSpan ttl, bool allowFrames)
    {
        internal readonly VisualSocketIdentity Identity = identity;
        internal readonly CreateVisualRun Command = command;
        internal readonly Guid ServerGeneration = serverGeneration;
        internal readonly SyntheticVisualSocketBroker.Run Transport = transport;
        internal readonly byte[] Digest = digest;
        internal readonly DateTimeOffset Expires = expires;
        internal readonly long Started = started;
        internal readonly TimeSpan Ttl = ttl;
        internal readonly bool AllowFrames = allowFrames;
        internal VisualSyntheticProducer? Producer;
        internal bool Retired;
        internal long HeartbeatSequence;
        internal long LastHeartbeat = started;
    }
}
