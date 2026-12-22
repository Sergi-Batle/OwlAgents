using System.Net.WebSockets;
using System.Text.Json;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.Api.Agents;

/// <summary>
/// Explicit host-owned FIXTURE adapter, never a production capture authority. Owns one wave6
/// coordinator and connects its capabilities to actual WS ingest. No DI/Program registration.
/// The host must keep this manager/broker exclusive; only this adapter may write fixture runs.
/// </summary>
public sealed class VisualSyntheticCoordinatorIngress : IDisposable
{
    private readonly object _gate = new();
    private readonly VisualSyntheticSessionCoordinator _coordinator;
    private readonly SyntheticVisualSocketBroker _broker;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _disposed;
    public bool Enabled { get; }

    public VisualSyntheticCoordinatorIngress(VisualSessionManager core, SyntheticVisualSocketBroker broker,
        IHostEnvironment environment, Func<string, string, bool> hostGrant,
        VisualSyntheticCoordinatorOptions? options = null, TimeProvider? time = null)
    {
        _broker = broker;
        Enabled = options?.EnableFixtureOnly == true && environment.EnvironmentName == "VisualSocketSynthetic" && broker.Enabled;
        _coordinator = new(core, broker, environment, hostGrant, options, time);
    }

    // HOST ONLY: no HTTP provisioning route, no broker credential is exported or accepted here.
    public VisualSyntheticResult<VisualSyntheticLease> ProvisionFixture(IAgentCallerContext caller,
        CreateVisualRun command, TimeSpan ttl, bool allowSyntheticFrames = false)
    {
        lock (_gate)
        {
            if (_disposed || !Enabled) return new(404);
            var result = _coordinator.ProvisionFixture(caller, command, ttl, allowSyntheticFrames);
            if (result.Value is not { } lease) return result;
            var id = lease.Correlation;
            var identity = new VisualSocketIdentity(id.OwnerUserId, id.WorkspaceId, id.RunId.ToString("D"), id.BrowserEpoch, id.TargetId);
            var entry = new Entry(new BoundCaller(id.OwnerUserId, caller.ClientId!), command, id);
            _entries.Add(id.RunId, entry);
            if (!_broker.BindFixtureOnlyIngress(identity, this))
            {
                _coordinator.RevokeFixture(entry.Caller, id.WorkspaceId, id.RunId);
                return new(404);
            }
            return result;
        }
    }

    public VisualSyntheticResult<VisualSyntheticCorrelation> Correlate(IAgentCallerContext caller,
        string workspace, Guid runId, string browserEpoch, string targetId, string tabId)
    {
        lock (_gate) return _disposed ? new(404) : _coordinator.Correlate(caller, workspace, runId, browserEpoch, targetId, tabId);
    }

    public bool RevokeFixture(IAgentCallerContext caller, string workspace, Guid runId)
    {
        lock (_gate) return !_disposed && _coordinator.RevokeFixture(caller, workspace, runId);
    }

    public void Sweep() { lock (_gate) { if (!_disposed) _coordinator.Sweep(); } }

    // Invoked OUTSIDE the broker lock. Global order is ingress -> coordinator -> broker, never
    // broker -> ingress. Revocation and the initiation of a new SendAsync share this gate.
    // External CORE/grant changes are revalidated here even without a scheduled Sweep.
    internal Task? GuardFixtureSend(VisualSocketIdentity identity, Func<Task?> send)
    {
        lock (_gate)
        {
            if (!Guid.TryParseExact(identity.RunId, "D", out var runId) || !_entries.TryGetValue(runId, out var entry) ||
                entry.Id.OwnerUserId != identity.OwnerUserId || entry.Id.WorkspaceId != identity.WorkspaceId ||
                entry.Id.BrowserEpoch != identity.BrowserEpoch || entry.Id.TargetId != identity.TargetId || !Live(entry)) return null;
            return send();
        }
    }

    private bool Live(Entry e) => !_disposed && Enabled && _coordinator.Correlate(e.Caller, e.Id.WorkspaceId,
        e.Id.RunId, e.Id.BrowserEpoch, e.Id.TargetId, e.Id.TabId).IsSuccess;

    internal async Task RunAsync(HttpContext http, IAgentCallerContext caller, string workspace,
        Func<bool> authorized, CancellationToken stopping)
    {
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stopping);
        Entry? entry = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(3));
            var first = await SocketWire.Receive(socket, 4096, handshake.Token);
            if (first is null || first.Value.Type != WebSocketMessageType.Text || !authorized()) throw new InvalidDataException();
            using var json = SocketWire.Json(first.Value.Bytes);
            entry = Accept(caller, workspace, json.RootElement);
            if (entry is null) throw new InvalidDataException();
            await SocketWire.SendJson(socket, new { op = "accepted" }, lifetime.Token);
            long acknowledgedObservation = 0;
            var sender = SendControls();
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var message = await SocketWire.Receive(socket, SocketWire.MaxFrameBytes, lifetime.Token);
                    if (message is null) break;
                    lock (_gate)
                    {
                        if (!authorized() || !Live(entry)) throw new InvalidDataException();
                        if (message.Value.Type == WebSocketMessageType.Binary)
                        {
                            if (!_coordinator.PublishFixtureFrame(entry.Producer!, message.Value.Bytes)) throw new InvalidDataException();
                        }
                        else
                        {
                            if (message.Value.Bytes.Length > 4096) throw new InvalidDataException();
                            using var data = SocketWire.Json(message.Value.Bytes);
                            if (!Observe(entry, data.RootElement)) throw new InvalidDataException();
                        }
                    }
                }
            }
            finally { lifetime.Cancel(); await sender; }

            async Task SendControls()
            {
                try
                {
                    while (!lifetime.IsCancellationRequested)
                    {
                        Task send;
                        lock (_gate)
                        {
                            if (!authorized() || !Live(entry)) return;
                            if (acknowledgedObservation != entry.Observations)
                            {
                                acknowledgedObservation = entry.Observations;
                                send = SocketWire.SendJson(socket, new { op = "observed", sequence = acknowledgedObservation }, lifetime.Token);
                            }
                            else send = _coordinator.SendFixtureDemandAsync(entry.Producer!, socket, lifetime.Token);
                        }
                        await send;
                        await Task.Delay(20, lifetime.Token);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
                finally { lifetime.Cancel(); }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or OperationCanceledException or WebSocketException) { }
        finally
        {
            lock (_gate)
            {
                if (entry?.Producer is { } producer) _coordinator.DisconnectFixtureProducer(producer);
            }
            await SocketWire.Close(socket);
        }
    }

    private Entry? Accept(IAgentCallerContext caller, string workspace, JsonElement hello)
    {
        lock (_gate)
        {
            if (_disposed || !Enabled || !SocketWire.Shape(hello, "op", "token", "ownerUserId", "workspaceId", "runId", "leaseId",
                    "generation", "browserEpoch", "targetId", "tabId", "browserContextId", "coreServerGeneration") ||
                SocketWire.Text(hello, "op") != "hello" || !Guid.TryParseExact(SocketWire.Text(hello, "runId"), "D", out var runId) ||
                !_entries.TryGetValue(runId, out var e) || e.Producer is not null ||
                caller.OwnerUserId != e.Id.OwnerUserId || workspace != e.Id.WorkspaceId || !Identity(e, hello) ||
                SocketWire.Text(hello, "ownerUserId") != caller.OwnerUserId || SocketWire.Text(hello, "workspaceId") != workspace ||
                SocketWire.Text(hello, "coreServerGeneration") != e.Id.CoreServerGeneration.ToString("D")) return null;
            var result = _coordinator.AcceptFixtureProducer(caller, workspace, runId, e.Id.LeaseId, e.Id.Generation,
                SocketWire.Text(hello, "token")!);
            if (result.Value is null) return null;
            e.Producer = result.Value;
            return e;
        }
    }

    private static bool Identity(Entry e, JsonElement m) => SocketWire.Text(m, "runId") == e.Id.RunId.ToString("D") &&
        SocketWire.Text(m, "leaseId") == e.Id.LeaseId.ToString("D") &&
        m.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number && g.TryGetInt64(out var gen) && gen == e.Id.Generation &&
        SocketWire.Text(m, "browserEpoch") == e.Id.BrowserEpoch && SocketWire.Text(m, "targetId") == e.Id.TargetId &&
        SocketWire.Text(m, "tabId") == e.Id.TabId && SocketWire.Text(m, "browserContextId") == e.Command.BrowserContextId;

    private bool Observe(Entry e, JsonElement m)
    {
        if (SocketWire.Text(m, "op") == "heartbeat")
            return SocketWire.Shape(m, "op", "sequence") && m.TryGetProperty("sequence", out var sequence) &&
                sequence.ValueKind == JsonValueKind.Number && sequence.TryGetInt64(out var n) &&
                _coordinator.HeartbeatFixtureProducer(e.Producer!, n);
        if (!SocketWire.Shape(m, "op", "runId", "leaseId", "generation", "browserEpoch", "targetId", "tabId", "browserContextId",
                "status", "ready", "visible", "focused", "composited", "captureRequested") || SocketWire.Text(m, "op") != "state" ||
            !Identity(e, m) || SocketWire.Text(m, "status") is not { } status ||
            !Enum.TryParse<VisualTabStatus>(status, false, out var parsed) || !Enum.IsDefined(parsed) || parsed.ToString() != status ||
            !SocketWire.Boolean(m, "ready", out var ready) || !SocketWire.Boolean(m, "visible", out var visible) ||
            !SocketWire.Boolean(m, "focused", out var focused) || !SocketWire.Boolean(m, "composited", out var composited) ||
            !SocketWire.Boolean(m, "captureRequested", out var requested)) return false;
        var observed = _coordinator.ObserveFixtureProducer(e.Producer!, new(e.Id.RunId, e.Id.BrowserEpoch, e.Id.TargetId,
            e.Command.BrowserContextId, e.Id.LeaseId, e.Id.Generation, parsed, "dashboard",
            ready ? VisualReadiness.Ready : VisualReadiness.Unknown, new(visible, focused), requested), composited);
        if (observed) e.Observations++;
        return observed;
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; _coordinator.Dispose(); }
    }

    private sealed record BoundCaller(string OwnerUserId, string ClientId) : IAgentCallerContext
    { public bool IsAuthenticated => true; }
    private sealed class Entry(BoundCaller caller, CreateVisualRun command, VisualSyntheticCorrelation id)
    {
        internal readonly BoundCaller Caller = caller;
        internal readonly CreateVisualRun Command = command;
        internal readonly VisualSyntheticCorrelation Id = id;
        internal VisualSyntheticProducer? Producer;
        internal long Observations;
    }
}
