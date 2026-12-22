using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace OwlAgents.Api.Agents;

/// <summary>Not a CORE adapter. Only an explicitly isolated synthetic host may provision this broker.</summary>
public sealed record VisualSocketOptions
{
    public bool EnableSyntheticTransport { get; init; }
    public int MaxRuns { get; init; } = 16;
    public int MaxViewersPerRun { get; init; } = 4;
}

public sealed record VisualSocketIdentity(string OwnerUserId, string WorkspaceId, string RunId,
    string BrowserEpoch, string TargetId)
{
    public string TabId => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(BrowserEpoch + ":" + TargetId)))[..24];
    internal bool Valid => Opaque(OwnerUserId) && Opaque(WorkspaceId) &&
        Guid.TryParseExact(RunId, "D", out var id) && id != Guid.Empty && id.ToString("D") == RunId &&
        Opaque(BrowserEpoch) && Opaque(TargetId);
    internal static bool Opaque(string? value) => value is { Length: >= 1 and <= 96 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');
}

// Host-only authority; no wire operation can grant any of these permissions.
public sealed record VisualSocketPermission(bool CanView = false, bool CaptureAllowed = false, bool RunOpen = false);
public sealed record VisualSocketAudit(long Sequence, string Code, string? RunId);
public sealed record VisualSocketCounters(int Viewers, bool ProducerAttached, long Accepted, long Dropped,
    long Sent, bool CaptureDemand);

/// <summary>
/// Bounded, ephemeral, synthetic-only transport. Tokens are stored as SHA256 digests, consumed atomically,
/// and never returned in audit. No browser/process/filesystem/network discovery, metadata adoption or CORE writes.
/// </summary>
public sealed class SyntheticVisualSocketBroker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly Queue<VisualSocketAudit> _audit = new();
    private readonly VisualSocketOptions _options;
    private readonly TimeProvider _time;
    private long _auditSequence;
    public bool Enabled => _options.EnableSyntheticTransport;

    public SyntheticVisualSocketBroker(VisualSocketOptions? options = null, TimeProvider? time = null)
    {
        _options = options ?? new();
        if (_options.MaxRuns is < 1 or > 64 || _options.MaxViewersPerRun is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(options));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Trusted fixture provisioning only. Secret returned once; no HTTP issuance endpoint exists.</summary>
    public string Provision(VisualSocketIdentity identity, TimeSpan ttl)
    {
        lock (_gate)
        {
            if (!Enabled || !identity.Valid || ttl <= TimeSpan.Zero || ttl > TimeSpan.FromMinutes(5))
                throw new InvalidOperationException("Synthetic provisioning denied.");
            foreach (var expired in _runs.Values.Where(r => r.Expires <= _time.GetUtcNow()).ToArray())
                Retire(expired, "EXPIRED");
            // Keep bounded tombstones: a runId or browser epoch is never re-adopted in this broker lifetime.
            if (_runs.Count >= _options.MaxRuns || _runs.ContainsKey(identity.RunId) ||
                _runs.Values.Any(r => r.Identity.BrowserEpoch == identity.BrowserEpoch || r.Identity.TabId == identity.TabId))
                throw new InvalidOperationException("Synthetic capacity or identity conflict.");
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            _runs.Add(identity.RunId, new(identity, SHA256.HashData(Encoding.ASCII.GetBytes(token)), _time.GetUtcNow() + ttl));
            Audit("PROVISIONED", identity.RunId);
            return token;
        }
    }

    public void SetPermission(VisualSocketIdentity identity, VisualSocketPermission permission)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(identity.RunId, out var run) || run.Identity != identity || !Alive(run))
                throw new InvalidOperationException("Unknown synthetic identity.");
            run.Permission = permission;
            if (!Eligible(run)) Flush(run);
            Pulse(run);
            Audit(Eligible(run) ? "PERMISSION_GRANTED" : "PERMISSION_DENIED", identity.RunId);
        }
    }

    // Only coordinator-owned fixture reservations may install this gate. Legacy runs remain unchanged.
    internal bool BindFixtureOnlyIngress(VisualSocketIdentity identity, VisualSyntheticCoordinatorIngress ingress)
    {
        lock (_gate)
        {
            if (!ingress.Enabled || !_runs.TryGetValue(identity.RunId, out var run) || run.Identity != identity ||
                !Alive(run) || !run.Consumed || !run.Producer || run.FixtureOnlyIngress is not null ||
                run.Permission != new VisualSocketPermission() || run.Viewers.Count != 0) return false;
            run.FixtureOnlyIngress = ingress;
            return true;
        }
    }

    public VisualSocketAudit[] AuditSnapshot() { lock (_gate) return _audit.ToArray(); }
    public VisualSocketCounters Counters(string runId)
    {
        lock (_gate)
        {
            var r = _runs[runId];
            return new(r.Viewers.Count, r.Producer, r.Accepted, r.Dropped, r.Sent, Demand(r));
        }
    }

    internal Run? Authenticate(string owner, string workspace, JsonElement hello)
    {
        lock (_gate)
        {
            if (!SocketWire.Shape(hello, "op", "token", "runId", "browserEpoch", "targetId") ||
                SocketWire.Text(hello, "op") != "hello") return Deny();
            var runId = SocketWire.Text(hello, "runId");
            var token = SocketWire.Text(hello, "token");
            if (runId is null || token is not { Length: 64 } || !token.All(c => char.IsAsciiHexDigitLower(c)) ||
                !_runs.TryGetValue(runId, out var run) || !Alive(run) || run.Consumed || run.Producer ||
                run.Identity.OwnerUserId != owner || run.Identity.WorkspaceId != workspace ||
                run.Identity.BrowserEpoch != SocketWire.Text(hello, "browserEpoch") ||
                run.Identity.TargetId != SocketWire.Text(hello, "targetId") ||
                !CryptographicOperations.FixedTimeEquals(run.TokenDigest, SHA256.HashData(Encoding.ASCII.GetBytes(token))))
                return Deny();
            run.Consumed = true;
            CryptographicOperations.ZeroMemory(run.TokenDigest);
            run.Producer = true;
            Audit("HELLO_ACCEPTED", runId);
            Pulse(run);
            return run;
        }
    }

    private Run? Deny() { Audit("HELLO_DENIED", null); return null; }
    internal Viewer? Attach(string owner, string workspace, string tabId)
    {
        lock (_gate)
        {
            var run = _runs.Values.FirstOrDefault(r => r.Identity.OwnerUserId == owner &&
                r.Identity.WorkspaceId == workspace && r.Identity.TabId == tabId);
            if (run is null || !Eligible(run) || run.Viewers.Count >= _options.MaxViewersPerRun) return null;
            var viewer = new Viewer(run, _time.GetUtcNow());
            run.Viewers.Add(viewer);
            Audit("VIEWER_ATTACHED", run.Identity.RunId);
            return viewer;
        }
    }

    internal void Detach(Viewer viewer)
    {
        lock (_gate)
        {
            var run = viewer.Run;
            if (!run.Viewers.Remove(viewer)) return;
            viewer.Pending = null;
            viewer.Credit = 0;
            Pulse(run);
            if (run.Viewers.Count == 0)
            {
                run.ProducerCredit = false;
                run.StopPending |= run.Started;
                Audit("LAST_VIEWER_RELEASED", run.Identity.RunId);
            }
        }
    }

    internal void Disconnect(Run run)
    {
        lock (_gate) Retire(run, "PRODUCER_DISCONNECTED");
    }
    internal bool CanContinue(Run run) { lock (_gate) return Alive(run) && run.Producer; }
    internal bool CanView(Viewer viewer) { lock (_gate) return Eligible(viewer.Run); }
    internal TimeSpan Remaining(Run run)
    {
        lock (_gate) return run.Expires - _time.GetUtcNow();
    }

    internal bool Observe(Run run, JsonElement state)
    {
        lock (_gate)
        {
            if (!Alive(run) || !SocketWire.Shape(state, "op", "status", "ready", "visible", "focused", "composited") ||
                SocketWire.Text(state, "op") != "state") return false;
            var status = SocketWire.Text(state, "status");
            if (status is not ("Running" or "Idle" or "Blocked" or "TwoFactor" or "Preserved" or "Closed" or "Unknown") ||
                !SocketWire.Boolean(state, "ready", out var ready) || !SocketWire.Boolean(state, "visible", out var visible) ||
                !SocketWire.Boolean(state, "focused", out var focused) || !SocketWire.Boolean(state, "composited", out var composited))
                return false;
            run.Ready = status is "Running" or "Idle" && ready && visible && focused && composited;
            // Privacy-sensitive states latch for this run. A worker cannot resume a 2FA/unknown dossier.
            if (status is "TwoFactor" or "Preserved" or "Closed" or "Unknown") run.PrivacyBlocked = true;
            if (!Eligible(run)) Flush(run);
            Pulse(run);
            Audit(run.Ready && !run.PrivacyBlocked ? "STATE_READY" : "STATE_BLOCKED", run.Identity.RunId);
            return true;
        }
    }

    internal bool Journal(Run run, JsonElement message)
    {
        lock (_gate)
        {
            var code = SocketWire.Text(message, "code");
            if (!SocketWire.Shape(message, "op", "code") || code is not ("FIXTURE_READY" or "FIXTURE_STOPPED")) return false;
            Audit(code, run.Identity.RunId);
            return true;
        }
    }

    internal bool Control(Viewer viewer, JsonElement message)
    {
        lock (_gate)
        {
            if (!Eligible(viewer.Run)) return false;
            switch (SocketWire.Text(message, "op"))
            {
                case "want":
                    if (!SocketWire.Shape(message, "op", "n") || !SocketWire.Integer(message, "n", 1, 8, out var n)) return false;
                    if (viewer.Credit == 0) { viewer.LastProgress = _time.GetUtcNow(); viewer.StaleNotified = false; }
                    viewer.Credit = Math.Min(8, viewer.Credit + n);
                    break;
                case "config":
                    if (!SocketWire.Shape(message, "op", "maxWidth", "maxHeight", "maxFps") ||
                        !SocketWire.Integer(message, "maxWidth", 1, 1280, out var w) ||
                        !SocketWire.Integer(message, "maxHeight", 1, 720, out var h) ||
                        !SocketWire.Integer(message, "maxFps", 1, 15, out var fps)) return false;
                    viewer.Width = w; viewer.Height = h; viewer.Fps = fps;
                    viewer.Pending = null;
                    break;
                case "pause":
                    if (!SocketWire.Shape(message, "op")) return false;
                    viewer.Paused = true; viewer.Pending = null; viewer.Credit = 0;
                    break;
                case "resume":
                case "keyframe":
                    if (!SocketWire.Shape(message, "op")) return false;
                    viewer.Paused = false; // No implicit credit and no page reload/input.
                    break;
                default: return false;
            }
            if (!Demand(viewer.Run)) viewer.Run.ProducerCredit = false;
            Pulse(viewer.Run);
            return true;
        }
    }

    internal Task? SendProducerControl(Run run, WebSocket socket, Func<bool> authorized, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!authorized()) return null;
            var control = ProducerControl(run);
            return control is null ? null : SocketWire.SendJson(socket, control, ct);
        }
    }

    private object? ProducerControl(Run run)
    {
        lock (_gate)
        {
            if (run.StopPending || !Demand(run))
            {
                run.StopPending = false;
                run.ProducerCredit = false;
                if (!run.Started) return null;
                run.Started = false;
                Audit("STOP_SCREENCAST", run.Identity.RunId);
                return new { op = "stop", reason = "NO_CAPTURE_DEMAND" };
            }
            if (run.ProducerCredit) return null;
            run.Started = true;
            run.ProducerCredit = true;
            var viewers = run.Viewers.Where(v => !v.Paused && v.Credit > 0).ToArray();
            return new { op = "want", n = 1, maxWidth = viewers.Max(v => v.Width),
                maxHeight = viewers.Max(v => v.Height), maxFps = viewers.Max(v => v.EffectiveFps) };
        }
    }

    internal bool Publish(Run run, byte[] frame)
    {
        lock (_gate)
        {
            if (!SocketWire.Frame(frame, out var seq, out var width, out var height) || seq <= run.LastSequence)
                return false;
            run.LastSequence = seq;
            if (!Demand(run) || !run.ProducerCredit)
            {
                run.Dropped++;
                Audit("FRAME_BLOCKED", run.Identity.RunId);
                return true;
            }
            run.ProducerCredit = false;
            run.Accepted++;
            foreach (var viewer in run.Viewers.Where(v => !v.Paused && v.Credit > 0))
            {
                if (width > viewer.Width || height > viewer.Height) { run.Dropped++; continue; }
                if (viewer.Pending is not null)
                {
                    run.Dropped++;
                    viewer.EffectiveFps = Math.Max(1, Math.Min(viewer.EffectiveFps, viewer.Fps) / 2);
                    viewer.Degraded = true;
                }
                viewer.Pending = frame; // Private immutable wire buffer, at most one per viewer.
                viewer.Signal.Writer.TryWrite(true);
            }
            Pulse(run);
            return true;
        }
    }

    // Recheck authority immediately before initiating the send, under the same lock as revocation.
    // Bytes already in an in-flight SendAsync cannot be recalled; no later send may start after revocation.
    internal Task? SendPending(Viewer viewer, WebSocket socket, Func<bool> authorized, CancellationToken ct)
        => viewer.Run.FixtureOnlyIngress is { } fixture
            ? fixture.GuardFixtureSend(viewer.Run.Identity, () => SendPendingCore(viewer, socket, authorized, ct))
            : SendPendingCore(viewer, socket, authorized, ct);

    private Task? SendPendingCore(Viewer viewer, WebSocket socket, Func<bool> authorized, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!authorized() || !Eligible(viewer.Run) || viewer.Paused || viewer.Credit <= 0 || viewer.Pending is null)
                return null;
            var now = _time.GetUtcNow();
            if (now < viewer.NextSend) return null;
            var frame = viewer.Pending;
            viewer.Pending = null;
            viewer.Credit--;
            viewer.LastProgress = now; viewer.StaleNotified = false;
            viewer.NextSend = now + TimeSpan.FromSeconds(1d / Math.Min(viewer.Fps, viewer.EffectiveFps));
            if (viewer.Degraded) { frame = (byte[])frame.Clone(); frame[1] |= 8; }
            viewer.Run.Sent++;
            Pulse(viewer.Run);
            return socket.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Binary, true, ct);
        }
    }

    internal Task? SendStale(SyntheticVisualSocketBroker.Viewer viewer, WebSocket socket, Func<bool> authorized, CancellationToken ct)
        => viewer.Run.FixtureOnlyIngress is { } fixture
            ? fixture.GuardFixtureSend(viewer.Run.Identity, () => SendStaleCore(viewer, socket, authorized, ct))
            : SendStaleCore(viewer, socket, authorized, ct);

    private Task? SendStaleCore(Viewer viewer, WebSocket socket, Func<bool> authorized, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!authorized() || !Eligible(viewer.Run) || viewer.Paused || viewer.Credit == 0 || viewer.StaleNotified ||
                _time.GetUtcNow() - viewer.LastProgress < TimeSpan.FromSeconds(3)) return null;
            viewer.StaleNotified = true;
            return SocketWire.SendJson(socket, new { op = "state", streamState = "STALE", reason = "NO_FRAMES_3S" }, ct);
        }
    }

    private bool Alive(Run r) => Enabled && !r.Retired && r.Expires > _time.GetUtcNow();
    private bool Eligible(Run r) => Alive(r) && r.Producer && r.Permission is { CanView: true, CaptureAllowed: true, RunOpen: true }
        && r.Ready && !r.PrivacyBlocked;
    private bool Demand(Run r) => Eligible(r) && r.Viewers.Any(v => !v.Paused && v.Credit > 0);
    private static void Flush(Run r)
    {
        r.ProducerCredit = false;
        r.StopPending |= r.Started;
        foreach (var viewer in r.Viewers) { viewer.Pending = null; viewer.Credit = 0; }
    }
    private static void Pulse(Run r)
    {
        r.Signal.Writer.TryWrite(true);
        foreach (var viewer in r.Viewers) viewer.Signal.Writer.TryWrite(true);
    }
    private void Retire(Run r, string code)
    {
        if (r.Retired) return;
        r.Retired = true; r.Producer = false; r.Ready = false;
        CryptographicOperations.ZeroMemory(r.TokenDigest);
        Flush(r); Pulse(r); Audit(code, r.Identity.RunId);
    }
    private void Audit(string code, string? runId)
    {
        _audit.Enqueue(new(++_auditSequence, code, runId));
        while (_audit.Count > 512) _audit.Dequeue();
    }
    internal static Channel<bool> Signal() => Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropOldest });
    internal sealed class Run(VisualSocketIdentity identity, byte[] digest, DateTimeOffset expires)
    {
        internal readonly VisualSocketIdentity Identity = identity;
        internal readonly byte[] TokenDigest = digest;
        internal readonly DateTimeOffset Expires = expires;
        internal readonly Channel<bool> Signal = SyntheticVisualSocketBroker.Signal();
        internal readonly HashSet<Viewer> Viewers = [];
        internal VisualSyntheticCoordinatorIngress? FixtureOnlyIngress;
        internal VisualSocketPermission Permission = new();
        internal bool Consumed, Producer, Ready, PrivacyBlocked, Retired, Started, ProducerCredit, StopPending;
        internal uint LastSequence;
        internal long Accepted, Dropped, Sent;
    }
    internal sealed class Viewer(Run run, DateTimeOffset attachedAt)
    {
        internal readonly Run Run = run;
        internal readonly Channel<bool> Signal = SyntheticVisualSocketBroker.Signal();
        internal int Credit, Width = 1280, Height = 720, Fps = 10, EffectiveFps = 15;
        internal bool Paused, Degraded, StaleNotified;
        internal byte[]? Pending;
        internal DateTimeOffset NextSend;
        internal DateTimeOffset LastProgress = attachedAt;
    }
}

public static class VisualIngestSocket
{
    internal static async Task RunAsync(HttpContext http, SyntheticVisualSocketBroker broker, string owner,
        string workspace, Func<bool> authorized, CancellationToken stopping)
    {
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stopping);
        SyntheticVisualSocketBroker.Run? run = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            handshake.CancelAfter(TimeSpan.FromSeconds(3));
            var first = await SocketWire.Receive(socket, 4096, handshake.Token);
            if (first is null || first.Value.Type != WebSocketMessageType.Text || !authorized())
                throw new InvalidDataException();
            using var json = SocketWire.Json(first.Value.Bytes);
            run = broker.Authenticate(owner, workspace, json.RootElement);
            if (run is null) throw new InvalidDataException();
            var remaining = broker.Remaining(run);
            if (remaining <= TimeSpan.Zero) throw new InvalidDataException();
            lifetime.CancelAfter(remaining);
            var sender = SendControls();
            try
            {
                while (broker.CanContinue(run) && authorized())
                {
                    var message = await SocketWire.Receive(socket, SocketWire.MaxFrameBytes, lifetime.Token);
                    if (message is null) break;
                    if (!authorized() || !broker.CanContinue(run)) break;
                    if (message.Value.Type == WebSocketMessageType.Binary)
                    {
                        if (!broker.Publish(run, message.Value.Bytes)) throw new InvalidDataException();
                    }
                    else
                    {
                        if (message.Value.Bytes.Length > 4096) throw new InvalidDataException();
                        using var data = SocketWire.Json(message.Value.Bytes);
                        var root = data.RootElement;
                        var valid = SocketWire.Text(root, "op") switch
                        {
                            "state" => broker.Observe(run, root),
                            "journal" => broker.Journal(run, root),
                            _ => false
                        };
                        if (!valid) throw new InvalidDataException();
                    }
                }
            }
            finally { lifetime.Cancel(); await sender; }

            async Task SendControls()
            {
                try
                {
                    while (!lifetime.IsCancellationRequested && broker.CanContinue(run) && authorized())
                    {
                        var send = broker.SendProducerControl(run, socket, authorized, lifetime.Token);
                        if (send is not null) await send;
                        await Task.Delay(20, lifetime.Token);
                        while (run.Signal.Reader.TryRead(out _)) { }
                    }
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException) { lifetime.Cancel(); }
                finally { lifetime.Cancel(); }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or OperationCanceledException or WebSocketException) { }
        finally
        {
            if (run is not null) broker.Disconnect(run);
            await SocketWire.Close(socket);
        }
    }
}

internal static class SocketWire
{
    internal const int MaxFrameBytes = 512 * 1024 + 26;
    internal static async Task<(WebSocketMessageType Type, byte[] Bytes)?> Receive(WebSocket socket, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketMessageType? type = null;
        var fragments = 0;
        do
        {
            var read = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (read.MessageType == WebSocketMessageType.Close) return null;
            if (++fragments > 1024 || type is not null && type != read.MessageType || output.Length + read.Count > limit)
                throw new InvalidDataException();
            type = read.MessageType;
            output.Write(buffer, 0, read.Count);
            if (read.EndOfMessage) break;
        } while (true);
        return (type!.Value, output.ToArray());
    }
    internal static JsonDocument Json(byte[] bytes) => JsonDocument.Parse(bytes,
        new JsonDocumentOptions { MaxDepth = 4, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
    internal static bool Shape(JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var properties = value.EnumerateObject().Select(p => p.Name).ToArray();
        return properties.Length == keys.Length && properties.Distinct(StringComparer.Ordinal).Count() == keys.Length &&
            keys.All(k => properties.Contains(k, StringComparer.Ordinal));
    }
    internal static string? Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    internal static bool Boolean(JsonElement value, string name, out bool result)
    {
        result = false;
        if (!value.TryGetProperty(name, out var prop) || prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        result = prop.GetBoolean(); return true;
    }
    internal static bool Integer(JsonElement value, string name, int min, int max, out int result)
    {
        result = 0;
        return value.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out result) && result >= min && result <= max;
    }
    internal static Task SendJson(WebSocket socket, object value, CancellationToken ct) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(value)), WebSocketMessageType.Text, true, ct);
    internal static async Task Close(WebSocket socket)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "SYNTHETIC_TRANSPORT_CLOSED", timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { socket.Abort(); }
    }

    // Header v1 is exactly 26 bytes, BIG-ENDIAN; structural JPEG only, never a pixel privacy classifier.
    internal static bool Frame(byte[] bytes, out uint sequence, out int width, out int height)
    {
        sequence = 0; width = height = 0;
        if (bytes.Length < 30 || bytes.Length > MaxFrameBytes || bytes[0] != 1 || (bytes[1] & 0xf0) != 0) return false;
        var b = bytes.AsSpan();
        width = BinaryPrimitives.ReadUInt16BigEndian(b[2..]);
        height = BinaryPrimitives.ReadUInt16BigEndian(b[4..]);
        var scale = BinaryPrimitives.ReadSingleBigEndian(b[6..]);
        sequence = BinaryPrimitives.ReadUInt32BigEndian(b[10..]);
        if (width is < 1 or > 1280 || height is < 1 or > 720 || !float.IsFinite(scale) || scale is < .25f or > 8 || sequence == 0 ||
            BinaryPrimitives.ReadUInt64BigEndian(b[14..]) > 9007199254740991UL ||
            BinaryPrimitives.ReadUInt32BigEndian(b[22..]) != bytes.Length - 26) return false;
        var jpeg = b[26..];
        if (jpeg[0] != 255 || jpeg[1] != 216 || jpeg[^2] != 255 || jpeg[^1] != 217) return false;
        var offset = 2;
        var found = false;
        while (offset + 4 <= jpeg.Length)
        {
            if (jpeg[offset++] != 255) return false;
            var marker = jpeg[offset++];
            if (marker == 218) return found; // Entropy is for a decoder, not the transport.
            if (marker is 0 or 216 or 217 or >= 224 and <= 239 or 254) return false; // No APP/COM metadata.
            var len = BinaryPrimitives.ReadUInt16BigEndian(jpeg[offset..]);
            if (len < 2 || offset + len > jpeg.Length) return false;
            if (marker is 192 or 193 or 194)
            {
                if (found || len < 8 || jpeg[offset + 2] != 8 ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 3)..]) != height ||
                    BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 5)..]) != width) return false;
                found = true;
            }
            offset += len;
        }
        return false;
    }
}
