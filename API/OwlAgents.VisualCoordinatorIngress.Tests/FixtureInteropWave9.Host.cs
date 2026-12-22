using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.VisualCoordinatorIngress.Tests.InteropWave9;

internal sealed record InteropCaller(string OwnerUserId) : IAgentCallerContext
{ public bool IsAuthenticated => true; public string ClientId => "wave9-private-parent"; }

internal sealed record RunSpec(string Slot, string Owner, string Workspace, Guid RunId, string Epoch, string Target,
    string Context, bool AllowFrames)
{
    internal static RunSpec Parse(JsonElement m)
    {
        if (!Protocol.Shape(m, "slot", "ownerUserId", "workspaceId", "runId", "browserEpoch", "targetId", "browserContextId", "allowSyntheticFrames"))
            throw new InvalidDataException();
        var slot = Protocol.Text(m, "slot"); var owner = Protocol.Text(m, "ownerUserId"); var workspace = Protocol.Text(m, "workspaceId");
        var epoch = Protocol.Text(m, "browserEpoch"); var target = Protocol.Text(m, "targetId"); var context = Protocol.Text(m, "browserContextId");
        var run = Protocol.Text(m, "runId");
        if (!Protocol.Opaque(slot, 32) || new[] { owner, workspace, epoch, target, context }.Any(s => !Protocol.Opaque(s)) ||
            !Guid.TryParseExact(run, "D", out var id) || id == Guid.Empty || id.ToString("D") != run) throw new InvalidDataException();
        return new(slot, owner, workspace, id, epoch, target, context, Protocol.Boolean(m, "allowSyntheticFrames"));
    }
}

internal sealed class SlotState(RunSpec spec)
{
    internal readonly RunSpec Spec = spec;
    internal readonly CreateVisualRun Command = new(spec.RunId, Guid.NewGuid(), Guid.NewGuid(), spec.Epoch,
        spec.Target, spec.Context, Guid.NewGuid(), 1, spec.Workspace);
    internal VisualSyntheticLease? Lease;
    internal VisualSyntheticCorrelation Binding = null!;
    internal DateTimeOffset Expires;
    internal int Revoked, ProducerRequests, ViewerRequests;
    internal string ConfigGrantKey = "";
    internal string? ProducerSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal string? ViewerSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal byte[] ProducerDigest = [], ViewerDigest = [], CoordinatorDigest = [];
    internal void SealCredentials()
    {
        ProducerDigest = SHA256.HashData(Encoding.ASCII.GetBytes(ProducerSecret!));
        ViewerDigest = SHA256.HashData(Encoding.ASCII.GetBytes(ViewerSecret!));
    }
    internal void ForgetBootstrap() { Lease = null; ProducerSecret = ViewerSecret = null; }
}

internal sealed class FixtureInteropWave9Host : IAsyncDisposable
{
    private readonly VisualSessionManager _core = new(new() { EnableSyntheticMetadata = true, MaxWorkers = 8 });
    private readonly SyntheticVisualSocketBroker _broker = new(new() { EnableSyntheticTransport = true });
    private readonly SlotState[] _slots;
    private WebApplication _app = null!;
    private VisualSyntheticCoordinatorIngress _ingress = null!;
    private bool _disposed;
    internal Uri Address = null!;
    internal readonly int TtlMs, HeartbeatMs;
    internal long StartedTimestamp;
    internal bool ListenerClosed;

    private FixtureInteropWave9Host(SlotState[] slots, int ttl, int heartbeat) => (_slots, TtlMs, HeartbeatMs) = (slots, ttl, heartbeat);

    internal static FixtureInteropWave9Host Create(JsonElement start)
    {
        if (!Protocol.Shape(start, "schema", "op", "id", "leaseTtlMs", "heartbeatTimeoutMs", "runs") || Protocol.Text(start, "op") != "start")
            throw new InvalidDataException();
        _ = Protocol.Id(start);
        var ttl = Protocol.Number(start, "leaseTtlMs", 1000, 120000);
        var heartbeat = Protocol.Number(start, "heartbeatTimeoutMs", 250, 5000);
        var runs = start.GetProperty("runs");
        if (runs.ValueKind != JsonValueKind.Array || runs.GetArrayLength() is < 1 or > 2) throw new InvalidDataException();
        var specs = runs.EnumerateArray().Select(RunSpec.Parse).ToArray();
        if (specs.Select(s => s.Slot).Distinct(StringComparer.Ordinal).Count() != specs.Length ||
            specs.Select(s => s.RunId).Distinct().Count() != specs.Length || specs.Select(s => s.Epoch).Distinct(StringComparer.Ordinal).Count() != specs.Length ||
            specs.Select(s => (s.Owner, s.Workspace)).Distinct().Count() != specs.Length) throw new InvalidDataException();
        // Reject case-folding aliases before IConfiguration can merge two distinct CORE scopes.
        if (specs.Select(s => s.Workspace).Distinct(StringComparer.Ordinal).Count() !=
            specs.Select(s => s.Workspace).Distinct(StringComparer.OrdinalIgnoreCase).Count()) throw new InvalidDataException();
        return new FixtureInteropWave9Host(specs.Select(s => new SlotState(s)).ToArray(), ttl, heartbeat);
    }

    internal async Task Initialize()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "VisualSocketSynthetic",
            ContentRootPath = Path.GetTempPath(), ApplicationName = typeof(FixtureInteropWave9Host).Assembly.GetName().Name });
        builder.Configuration.Sources.Clear(); builder.Logging.ClearProviders();
        var config = new Dictionary<string, string?> { ["Visual:Enabled"] = "true", ["Visual:SyntheticSocketsEnabled"] = "true",
            ["Visual:SyntheticCoordinatorIngressEnabled"] = "true" };
        foreach (var group in _slots.GroupBy(s => s.Spec.Workspace, StringComparer.Ordinal))
        {
            var i = 0; foreach (var s in group)
            {
                s.ConfigGrantKey = $"Visual:Workspaces:{group.Key}:Owners:{i++}";
                config[s.ConfigGrantKey] = s.Spec.Owner;
            }
        }
        builder.Configuration.AddInMemoryCollection(config);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        bool Grant(string owner, string workspace) => !_disposed && _slots.Any(s => s.Spec.Owner == owner && s.Spec.Workspace == workspace && Volatile.Read(ref s.Revoked) == 0);
        _ingress = new(_core, _broker, builder.Environment, Grant, new() { EnableFixtureOnly = true, HeartbeatTimeout = TimeSpan.FromMilliseconds(HeartbeatMs) });
        foreach (var s in _slots) s.SealCredentials();
        builder.Services.AddSingleton(this); builder.Services.AddSingleton(_broker); builder.Services.AddSingleton(_ingress);
        builder.Services.AddSingleton<IVisualSessionManager>(_core);
        builder.Services.AddHttpContextAccessor(); builder.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
        builder.Services.AddAuthentication("private-wave9").AddScheme<AuthenticationSchemeOptions, FixtureInteropWave9Authentication>("private-wave9", _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("AgentApi", p => p.AddAuthenticationSchemes("private-wave9")
            .RequireAssertion(c => AgentApiAuthorization.IsAllowed(c, true, false))));
        _app = builder.Build();
        _app.UseWebSockets(); _app.UseAuthentication();
        // An additional HOST-ONLY credential scope/role restriction. Existing endpoint source is unchanged.
        _app.Use(async (http, next) =>
        {
            var slotName = http.User.FindFirst("wave9-slot")?.Value;
            var role = http.User.FindFirst("wave9-role")?.Value;
            var slot = _slots.SingleOrDefault(s => s.Spec.Slot == slotName);
            if (slot is null) { await next(http); return; } // existing policy returns 401 without credentials
            var query = http.Request.Query;
            var workspace = query.TryGetValue("workspaceId", out var w) && w.Count == 1 ? w[0] : null;
            var producerPath = "/api/v1/agents/visual/ingest";
            var viewerPath = "/api/v1/agents/visual/tabs/" + slot.Binding.TabId + "/frames";
            var path = http.Request.Path.Value;
            var metadata = path is "/api/v1/agents/visual/health" or "/api/v1/agents/visual/sessions" or "/api/v1/agents/visual/events";
            if (Volatile.Read(ref slot.Revoked) != 0 || workspace != slot.Spec.Workspace || query.Keys.Any(k => k != "workspaceId") ||
                http.Request.Headers.ContainsKey("Origin") || http.Request.Method != "GET" ||
                !(metadata || role == "producer" && path == producerPath || role == "viewer" && path == viewerPath))
            {
                http.Response.Headers.CacheControl = "no-store"; http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                http.Response.StatusCode = 404; return;
            }
            var producer = role == "producer" && path == producerPath && http.WebSockets.IsWebSocketRequest;
            var viewer = role == "viewer" && path == viewerPath && http.WebSockets.IsWebSocketRequest;
            if (producer) Interlocked.Increment(ref slot.ProducerRequests);
            if (viewer) Interlocked.Increment(ref slot.ViewerRequests);
            try { await next(http); }
            finally { if (producer) Interlocked.Decrement(ref slot.ProducerRequests); if (viewer) Interlocked.Decrement(ref slot.ViewerRequests); }
        });
        _app.UseAuthorization(); _app.MapVisualSessionEndpoints(); _app.MapVisualSocketEndpoints();
        await _app.StartAsync();
        var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        if (addresses.Count != 1 || !Uri.TryCreate(addresses.Single(), UriKind.Absolute, out var address) ||
            address.Scheme != "http" || address.Host != "127.0.0.1" || address.Port <= 0) throw new InvalidDataException();
        Address = address;
        StartedTimestamp = Stopwatch.GetTimestamp();
        foreach (var slot in _slots)
        {
            var provisioned = _ingress.ProvisionFixture(new InteropCaller(slot.Spec.Owner), slot.Command, TimeSpan.FromMilliseconds(TtlMs), slot.Spec.AllowFrames);
            if (!provisioned.IsSuccess || provisioned.Value is not { } lease) throw new InvalidDataException();
            slot.Lease = lease; slot.Binding = lease.Correlation; slot.Expires = lease.ExpiresAt;
            slot.CoordinatorDigest = SHA256.HashData(Encoding.ASCII.GetBytes(lease.Token));
        }
    }

    internal object Bootstrap() => new { sensitive = true, loopbackBaseUrl = Address.ToString(), controlTimeoutMs = Protocol.ControlTimeoutMs,
        heartbeatTimeoutMs = HeartbeatMs, leases = _slots.Select(s => new {
            slot = s.Spec.Slot, expiresAt = s.Expires,
            binding = new { ownerUserId = s.Spec.Owner, workspaceId = s.Spec.Workspace, runId = s.Command.RunId,
                leaseId = s.Command.LeaseId, generation = s.Command.Generation, browserEpoch = s.Spec.Epoch,
                targetId = s.Spec.Target, tabId = s.Binding.TabId, browserContextId = s.Spec.Context, coreServerGeneration = s.Binding.CoreServerGeneration },
            producer = new { url = Ws("ingest", s.Spec.Workspace), authorization = "Bearer " + s.ProducerSecret,
                hello = new { op = "hello", token = s.Lease!.Token, ownerUserId = s.Spec.Owner, workspaceId = s.Spec.Workspace,
                    runId = s.Command.RunId, leaseId = s.Command.LeaseId, generation = s.Command.Generation,
                    browserEpoch = s.Spec.Epoch, targetId = s.Spec.Target, tabId = s.Binding.TabId,
                    browserContextId = s.Spec.Context, coreServerGeneration = s.Binding.CoreServerGeneration } },
            viewer = new { url = Ws("tabs/" + s.Binding.TabId + "/frames", s.Spec.Workspace), authorization = "Bearer " + s.ViewerSecret },
            state = new { op = "state", runId = s.Command.RunId, leaseId = s.Command.LeaseId, generation = s.Command.Generation,
                browserEpoch = s.Spec.Epoch, targetId = s.Spec.Target, tabId = s.Binding.TabId, browserContextId = s.Spec.Context,
                status = "Running", ready = false, visible = false, focused = false, composited = false, captureRequested = false }
        }).ToArray() };
    private string Ws(string path, string workspace) => new UriBuilder(Address) { Scheme = "ws", Path = "/api/v1/agents/visual/" + path,
        Query = "workspaceId=" + Uri.EscapeDataString(workspace) }.Uri.ToString();
    internal void ForgetBootstrap() { foreach (var s in _slots) s.ForgetBootstrap(); }
    internal void Sweep() => _ingress.Sweep();
    internal object[] Status() => _slots.Where(s => s.Binding is not null).Select(Status).ToArray();
    private object Status(SlotState s)
    {
        var correlation = _ingress.Correlate(new InteropCaller(s.Spec.Owner), s.Spec.Workspace, s.Command.RunId, s.Spec.Epoch, s.Spec.Target, s.Binding.TabId);
        var run = _core.GetRunScoped(s.Spec.Owner, s.Spec.Workspace, s.Command.RunId).Value;
        var tab = _core.GetTabScoped(s.Spec.Owner, s.Spec.Workspace, s.Binding.TabId).Value;
        var counts = _broker.Counters(s.Command.RunId.ToString("D"));
        return new { slot = s.Spec.Slot, runId = s.Command.RunId, leaseId = s.Command.LeaseId, generation = s.Command.Generation,
            coreServerGeneration = s.Binding.CoreServerGeneration, live = correlation.IsSuccess,
            coreStatus = run?.Status.ToString(), coreReason = run?.Reason.ToString(),
            producerAccepted = correlation.IsSuccess && run?.Status == VisualRunStatus.Open && counts.ProducerAttached && Volatile.Read(ref s.ProducerRequests) > 0,
            // CORE versions also advance on hello/lifecycle commits. Only this exclusive
            // ingress writer sets dashboard on a state observation; never call a version bump an ACK.
            observed = correlation.IsSuccess && run?.Status == VisualRunStatus.Open && tab?.SafeRoute == "dashboard",
            ready = tab?.Readiness == VisualReadiness.Ready, visible = tab?.Focus.Visible == true, focused = tab?.Focus.HasFocus == true,
            coreCaptureAllowed = false, syntheticFixtureFramesAllowed = correlation.Value?.SyntheticFixtureFramesAllowed == true,
            viewers = counts.Viewers, producerReservedOrAttached = counts.ProducerAttached,
            activeProducerRequests = Volatile.Read(ref s.ProducerRequests), activeViewerRequests = Volatile.Read(ref s.ViewerRequests),
            acceptedFrames = counts.Accepted, droppedFrames = counts.Dropped, sentFrames = counts.Sent, captureDemand = counts.CaptureDemand };
    }
    internal object Revoke(string name)
    {
        var slot = _slots.SingleOrDefault(s => s.Spec.Slot == name) ?? throw new InvalidDataException();
        var wasLive = _ingress.Correlate(new InteropCaller(slot.Spec.Owner), slot.Spec.Workspace, slot.Command.RunId,
            slot.Spec.Epoch, slot.Spec.Target, slot.Binding.TabId).IsSuccess;
        _ingress.RevokeFixture(new InteropCaller(slot.Spec.Owner), slot.Spec.Workspace, slot.Command.RunId);
        Volatile.Write(ref slot.Revoked, 1);
        _app.Configuration[slot.ConfigGrantKey] = null; // also invalidates existing metadata/SSE grant checks
        return new { slot = name, terminal = true, alreadyTerminal = !wasLive, run = Status(slot) };
    }

    internal bool IsCredentialText(string text)
    {
        if (text.Length != 64 || !text.All(char.IsAsciiHexDigitLower)) return false;
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(text));
        return _slots.Any(s => CryptographicOperations.FixedTimeEquals(digest, s.ProducerDigest) ||
            CryptographicOperations.FixedTimeEquals(digest, s.ViewerDigest) || CryptographicOperations.FixedTimeEquals(digest, s.CoordinatorDigest));
    }

    internal (SlotState Slot, string Role)? Authenticate(string header)
    {
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length != 71 || !header[7..].All(char.IsAsciiHexDigitLower)) return null;
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(header[7..]));
        foreach (var s in _slots)
        {
            if (CryptographicOperations.FixedTimeEquals(digest, s.ProducerDigest)) return (s, "producer");
            if (CryptographicOperations.FixedTimeEquals(digest, s.ViewerDigest)) return (s, "viewer");
        }
        return null;
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true; _ingress?.Dispose();
        foreach (var s in _slots) { Volatile.Write(ref s.Revoked, 1); s.ForgetBootstrap(); }
        if (_app is null) { ListenerClosed = true; return; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await _app.StopAsync(timeout.Token); await _app.DisposeAsync();
        if (Address is null) { ListenerClosed = true; return; }
        using var probe = new TcpClient();
        try { await probe.ConnectAsync(IPAddress.Loopback, Address.Port, timeout.Token); }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { ListenerClosed = true; }
        if (!ListenerClosed) throw new InvalidDataException();
    }
}

internal sealed class FixtureInteropWave9Authentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, FixtureInteropWave9Host host) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var entry = host.Authenticate(Request.Headers.Authorization.ToString());
        if (entry is null) return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new(AgentApiKeyHandler.OwnerClaim, entry.Value.Slot.Spec.Owner),
            new(AgentApiKeyHandler.ClientIdClaim, "wave9-private-parent"), new("wave9-slot", entry.Value.Slot.Spec.Slot),
            new("wave9-role", entry.Value.Role)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
