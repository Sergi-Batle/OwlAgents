using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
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
using OwlAgents.VisualEndToEnd.Tests;

namespace OwlAgents.VisualCoordinatorIngress.Tests;

internal sealed record Caller(string OwnerUserId, bool IsAuthenticated = true, string? ClientId = "fixture") : IAgentCallerContext;
internal sealed record Run(CreateVisualRun Command, VisualSyntheticLease Lease)
{
    internal string Owner => Lease.Correlation.OwnerUserId;
    internal string Workspace => Command.WorkspaceId;
    internal object Hello(string? token = null) => new { op = "hello", token = token ?? Lease.Token,
        ownerUserId = Owner, workspaceId = Workspace, runId = Command.RunId.ToString("D"), leaseId = Command.LeaseId.ToString("D"),
        generation = Command.Generation, browserEpoch = Command.BrowserEpoch, targetId = Command.TargetId,
        tabId = Lease.Correlation.TabId, browserContextId = Command.BrowserContextId,
        coreServerGeneration = Lease.Correlation.CoreServerGeneration.ToString("D") };
    internal object State(bool requested = true, string status = "Running", bool ready = true,
        bool visible = true, bool focused = true, bool composited = true) => new { op = "state", runId = Command.RunId.ToString("D"),
        leaseId = Command.LeaseId.ToString("D"), generation = Command.Generation, browserEpoch = Command.BrowserEpoch,
        targetId = Command.TargetId, tabId = Lease.Correlation.TabId, browserContextId = Command.BrowserContextId,
        status, ready, visible, focused, composited, captureRequested = requested };
}

internal sealed class Fixture : IAsyncDisposable
{
    internal static readonly ConcurrentBag<string> Addresses = [], Released = [];
    internal readonly VisualSessionManager Core = new(new() { EnableSyntheticMetadata = true, MaxWorkers = 8 });
    internal readonly SyntheticVisualSocketBroker Broker = new(new() { EnableSyntheticTransport = true });
    internal VisualSyntheticCoordinatorIngress Ingress = null!;
    internal WebApplication App = null!;
    internal HttpClient Http = null!;
    internal Uri Address = null!;
    internal IConfiguration Configuration => App.Configuration;
    private readonly List<SocketPeer> _peers = [];

    internal static async Task<Fixture> Start(string environment = "VisualSocketSynthetic", bool? fixtureOption = true,
        bool routeFlag = true, bool registerIngress = true, TimeSpan? heartbeat = null)
    {
        var f = new Fixture();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment,
            Args = [], ContentRootPath = Path.GetTempPath() });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Visual:Enabled"] = "true", ["Visual:SyntheticSocketsEnabled"] = "true",
            ["Visual:SyntheticCoordinatorIngressEnabled"] = routeFlag.ToString(),
            ["Visual:Workspaces:project-A:Owners:0"] = "alice", ["Visual:Workspaces:project-A:Owners:1"] = "bob",
            ["Visual:Workspaces:project-B:Owners:0"] = "alice", ["Visual:Workspaces:project-B:Owners:1"] = "bob" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        // The same exact host grant is consulted by endpoint scope resolution and coordinator liveness.
        bool Grant(string owner, string workspace) => builder.Configuration.GetSection("Visual:Workspaces").GetChildren()
            .SingleOrDefault(s => s.Key == workspace)?.GetSection("Owners").GetChildren().Any(g => g.Value == owner) == true &&
            bool.TryParse(builder.Configuration["Visual:Enabled"], out var metadata) && metadata &&
            bool.TryParse(builder.Configuration["Visual:SyntheticSocketsEnabled"], out var transport) && transport &&
            bool.TryParse(builder.Configuration["Visual:SyntheticCoordinatorIngressEnabled"], out var ingress) && ingress;
        f.Ingress = new(f.Core, f.Broker, builder.Environment, Grant, fixtureOption is null ? null :
            new() { EnableFixtureOnly = fixtureOption.Value, HeartbeatTimeout = heartbeat ?? TimeSpan.FromSeconds(5) });
        builder.Services.AddSingleton(f.Broker);
        if (registerIngress) builder.Services.AddSingleton(f.Ingress);
        builder.Services.AddSingleton<IVisualSessionManager>(f.Core);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("AgentApi", p => p.AddAuthenticationSchemes("fixture")
            .RequireAssertion(c => AgentApiAuthorization.IsAllowed(c, true, false))));
        f.App = builder.Build();
        f.App.UseWebSockets(); f.App.UseAuthentication(); f.App.UseAuthorization();
        f.App.MapVisualSessionEndpoints(); f.App.MapVisualSocketEndpoints();
        try
        {
            await f.App.StartAsync();
            var addresses = f.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            Check.Equal(1, addresses.Count, "one owned listener"); f.Address = new(addresses.Single());
            Check.That(IPAddress.TryParse(f.Address.Host, out var ip) && IPAddress.IsLoopback(ip) && f.Address.Port > 0,
                "actual bound endpoint is loopback ephemeral");
            Addresses.Add(f.Address.ToString());
            f.Http = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = f.Address };
            return f;
        }
        catch { f.Ingress.Dispose(); await f.App.DisposeAsync(); throw; }
    }

    internal Run Provision(string owner = "alice", string workspace = "project-A", bool frames = true, TimeSpan? ttl = null)
    {
        var c = Command(workspace);
        var r = Ingress.ProvisionFixture(new Caller(owner), c, ttl ?? TimeSpan.FromSeconds(30), frames);
        Check.Equal(200, r.StatusCode, "host provisioning"); return new(c, r.Value!);
    }
    internal static CreateVisualRun Command(string workspace = "project-A") => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        "epoch-" + Guid.NewGuid().ToString("N"), "target-" + Guid.NewGuid().ToString("N"),
        "context-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1, workspace);
    internal Task<SocketPeer> Ingest(string owner = "alice", string workspace = "project-A") =>
        Connect("ingest?workspaceId=" + workspace, owner);
    internal Task<SocketPeer> Viewer(Run r) => Connect("tabs/" + r.Lease.Correlation.TabId + "/frames?workspaceId=" + r.Workspace, r.Owner);
    internal async Task UpgradeDenied(string path, string owner = "alice")
    {
        try { await using var unexpected = await Connect(path, owner); }
        catch (WebSocketException) { return; }
        throw new Exception("unauthorized WS upgrade unexpectedly succeeded");
    }
    private async Task<SocketPeer> Connect(string path, string owner)
    {
        var ws = new ClientWebSocket(); ws.Options.Proxy = null;
        ws.Options.SetRequestHeader("Authorization", "Bearer " + owner);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await ws.ConnectAsync(new Uri(Address.ToString().Replace("http://", "ws://") + "api/v1/agents/visual/" + path), timeout.Token); }
        catch { ws.Dispose(); throw; }
        var peer = new SocketPeer(ws); lock (_peers) _peers.Add(peer); return peer;
    }
    internal async Task<Producer> Producer(Run r, bool heartbeat = true, bool requested = true)
    {
        var peer = await Ingest(r.Owner, r.Workspace);
        await peer.Json(r.Hello()); await peer.Control("accepted");
        var p = new Producer(peer, heartbeat);
        await p.Json(r.State(requested)); await peer.Control("observed");
        Check.Equal(VisualTabStatus.Running, Core.GetTabScoped(r.Owner, r.Workspace, r.Lease.Correlation.TabId).Value!.Status, "CORE observation committed before ACK");
        return p;
    }
    internal VisualSocketCounters Counters(Run r) => Broker.Counters(r.Command.RunId.ToString("D"));
    // Observation-only barrier for two independent WS receives; no sleep and no authority mutation.
    internal bool AllViewersCredited(Run r, int count)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var gate = typeof(SyntheticVisualSocketBroker).GetField("_gate", flags)!.GetValue(Broker)!;
        lock (gate)
        {
            var runs = (System.Collections.IDictionary)typeof(SyntheticVisualSocketBroker).GetField("_runs", flags)!.GetValue(Broker)!;
            var run = runs[r.Command.RunId.ToString("D")]!;
            var viewers = ((System.Collections.IEnumerable)run.GetType().GetField("Viewers", flags)!.GetValue(run)!).Cast<object>().ToArray();
            return viewers.Length == count && viewers.All(v => (int)v.GetType().GetField("Credit", flags)!.GetValue(v)! > 0);
        }
    }
    internal async Task<HttpResponseMessage> Get(string path, string? owner = "alice", string? origin = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/" + path);
        if (owner is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        if (origin is not null) req.Headers.Add("Origin", origin);
        return await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
    }
    internal async Task<JsonElement> Snapshot(string owner = "alice", string workspace = "project-A")
    {
        using var response = await Get("sessions?workspaceId=" + workspace, owner);
        Check.Equal(HttpStatusCode.OK, response.StatusCode, "REST snapshot");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); return json.RootElement.Clone();
    }
    public async ValueTask DisposeAsync()
    {
        Ingress.Dispose();
        SocketPeer[] peers; lock (_peers) peers = _peers.ToArray();
        foreach (var peer in peers) await peer.DisposeAsync();
        Http.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await App.StopAsync(timeout.Token); await App.DisposeAsync();
        // Do not claim cleanup if our actual bound port still accepts connections. Never kill a PID.
        using var probe = new TcpClient();
        try { await probe.ConnectAsync(IPAddress.Parse(Address.Host), Address.Port, timeout.Token); throw new Exception("fixture port still open"); }
        catch (SocketException) { Released.Add(Address.ToString()); }
    }
}

internal sealed class Producer : IAsyncDisposable
{
    internal readonly SocketPeer Peer;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _heartbeats;
    internal Producer(SocketPeer peer, bool heartbeat)
    {
        Peer = peer;
        _heartbeats = heartbeat ? Heartbeats() : Task.CompletedTask;
    }
    private async Task Heartbeats()
    {
        long n = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(80, _stop.Token);
                await Json(new { op = "heartbeat", sequence = ++n });
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
    }
    internal async Task Json(object value)
    { await _send.WaitAsync(); try { await Peer.Json(value); } finally { _send.Release(); } }
    internal async Task Frame(byte[] frame)
    { await _send.WaitAsync(); try { await Peer.Frame(frame); } finally { _send.Release(); } }
    public async ValueTask DisposeAsync()
    { _stop.Cancel(); await _heartbeats; await Peer.DisposeAsync(); _send.Dispose(); _stop.Dispose(); }
}

internal sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var value = Request.Headers.Authorization.ToString();
        if (value is not ("Bearer alice" or "Bearer bob")) return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new(AgentApiKeyHandler.OwnerClaim, value[7..]),
            new(AgentApiKeyHandler.ClientIdClaim, "fixture")], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
