using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.VisualCoordinator.Tests;

internal sealed record Caller(string OwnerUserId, bool IsAuthenticated = true, string? ClientId = "fixture") : IAgentCallerContext;
internal sealed class Clock : TimeProvider
{
    private DateTimeOffset _utc = DateTimeOffset.UtcNow;
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public override DateTimeOffset GetUtcNow() => _utc;
    internal void Advance(TimeSpan elapsed) { _ticks += elapsed.Ticks; _utc += elapsed; }
    internal void RewindUtc(TimeSpan elapsed) => _utc -= elapsed;
}
internal sealed class EnvironmentStub(string name) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = name;
    public string ApplicationName { get; set; } = "CoordinatorFixture";
    public string ContentRootPath { get; set; } = Path.GetTempPath();
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
internal sealed class Fixture : IDisposable
{
    internal readonly VisualSessionManager Core;
    internal readonly SyntheticVisualSocketBroker Broker;
    internal readonly VisualSyntheticSessionCoordinator Coordinator;
    internal readonly ConcurrentDictionary<(string Owner, string Workspace), bool> Grants = new();
    internal Fixture(TimeProvider? time = null, string environment = "VisualSocketSynthetic", bool enabled = true,
        bool brokerEnabled = true, bool coreEnabled = true, int maxWorkers = 8, TimeSpan? heartbeat = null)
    {
        foreach (var owner in new[] { "alice", "bob" }) foreach (var workspace in new[] { "project-A", "project-B" })
            Grants[(owner, workspace)] = true;
        Core = new(new() { EnableSyntheticMetadata = coreEnabled, MaxWorkers = maxWorkers }, timeProvider: time);
        Broker = new(new() { EnableSyntheticTransport = brokerEnabled }, time);
        Coordinator = new(Core, Broker, new EnvironmentStub(environment),
            (o, w) => Grants.TryGetValue((o, w), out var allowed) && allowed,
            new() { EnableFixtureOnly = enabled, HeartbeatTimeout = heartbeat ?? TimeSpan.FromSeconds(5) }, time);
    }
    internal static CreateVisualRun Command(string workspace = "project-A") => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        "epoch-" + Guid.NewGuid().ToString("N"), "target-" + Guid.NewGuid().ToString("N"),
        "context-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1, workspace);
    internal (CreateVisualRun Command, VisualSyntheticLease Lease) Provision(string owner = "alice", string workspace = "project-A",
        bool frames = false, TimeSpan? ttl = null)
    {
        var command = Command(workspace);
        var result = Coordinator.ProvisionFixture(new Caller(owner), command, ttl ?? TimeSpan.FromMinutes(1), frames);
        Check.Equal(200, result.StatusCode);
        return (command, result.Value!);
    }
    internal VisualSyntheticProducer Accept(CreateVisualRun command, VisualSyntheticLease lease, string owner = "alice")
    {
        var result = Coordinator.AcceptFixtureProducer(new Caller(owner), command.WorkspaceId, command.RunId,
            command.LeaseId, command.Generation, lease.Token);
        Check.Equal(200, result.StatusCode); return result.Value!;
    }
    internal static ObserveVisualTab Observation(CreateVisualRun c, bool requested = true) => new(c.RunId, c.BrowserEpoch,
        c.TargetId, c.BrowserContextId, c.LeaseId, c.Generation, VisualTabStatus.Running, "dashboard", VisualReadiness.Ready,
        new(true, true), requested);
    internal VisualSyntheticResult<VisualSyntheticCorrelation> Correlate(CreateVisualRun c, VisualSyntheticLease lease, string owner = "alice") =>
        Coordinator.Correlate(new Caller(owner), c.WorkspaceId, c.RunId, c.BrowserEpoch, c.TargetId, lease.Correlation.TabId);
    public void Dispose() => Coordinator.Dispose();
}

internal sealed class Loopback : IAsyncDisposable
{
    internal static readonly ConcurrentBag<string> Addresses = [];
    internal readonly Fixture State = new();
    internal WebApplication App = null!;
    internal HttpClient Http = null!;
    internal Uri Address = null!;
    private readonly List<ClientWebSocket> _sockets = [];
    internal static async Task<Loopback> Start()
    {
        var f = new Loopback();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "VisualSocketSynthetic",
            Args = [], ContentRootPath = Path.GetTempPath() });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Visual:Enabled"] = "true", ["Visual:SyntheticSocketsEnabled"] = "true",
            ["Visual:Workspaces:project-A:Owners:0"] = "alice", ["Visual:Workspaces:project-A:Owners:1"] = "bob",
            ["Visual:Workspaces:project-B:Owners:0"] = "alice", ["Visual:Workspaces:project-B:Owners:1"] = "bob" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(f.State.Broker);
        builder.Services.AddSingleton<IVisualSessionManager>(f.State.Core);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("AgentApi", p => p.AddAuthenticationSchemes("fixture")
            .RequireAssertion(c => AgentApiAuthorization.IsAllowed(c, true, false))));
        f.App = builder.Build();
        f.App.UseWebSockets(); f.App.UseAuthentication(); f.App.UseAuthorization();
        f.App.MapVisualSessionEndpoints(); f.App.MapVisualSocketEndpoints();
        await f.App.StartAsync();
        var addresses = f.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        Check.Equal(1, addresses.Count); f.Address = new(addresses.Single());
        Check.That(IPAddress.IsLoopback(IPAddress.Parse(f.Address.Host)) && f.Address.Port > 0, "bound loopback");
        Addresses.Add(f.Address.ToString());
        f.Http = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = f.Address };
        return f;
    }
    internal async Task<ClientWebSocket> Viewer(VisualSyntheticLease lease, string owner)
    {
        var ws = new ClientWebSocket(); ws.Options.Proxy = null;
        ws.Options.SetRequestHeader("Authorization", "Bearer " + owner);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await ws.ConnectAsync(new UriBuilder(Address) { Scheme = "ws", Path = "/api/v1/agents/visual/tabs/" + lease.Correlation.TabId + "/frames",
            Query = "workspaceId=" + lease.Correlation.WorkspaceId }.Uri, timeout.Token); }
        catch { ws.Dispose(); throw; }
        _sockets.Add(ws); return ws;
    }
    internal async Task<ClientWebSocket> OldIngest(string owner)
    {
        var ws = new ClientWebSocket(); ws.Options.Proxy = null;
        ws.Options.SetRequestHeader("Authorization", "Bearer " + owner);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await ws.ConnectAsync(new UriBuilder(Address) { Scheme = "ws", Path = "/api/v1/agents/visual/ingest",
            Query = "workspaceId=project-A" }.Uri, timeout.Token); }
        catch { ws.Dispose(); throw; }
        _sockets.Add(ws); return ws;
    }
    internal async Task<HttpResponseMessage> Get(string path, string owner = "alice")
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        return await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
    }
    public async ValueTask DisposeAsync()
    {
        State.Dispose();
        foreach (var socket in _sockets) { socket.Abort(); socket.Dispose(); }
        Http.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await App.StopAsync(timeout.Token); await App.DisposeAsync();
    }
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

// Producer control sink ONLY. Viewer network below uses actual ClientWebSocket/Kestrel.
internal sealed class ControlSink : WebSocket
{
    internal readonly List<string> Messages = [];
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => Task.CompletedTask;
    public override void Dispose() { }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken ct) => throw new NotSupportedException();
    public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType t, bool end, CancellationToken ct)
    { Messages.Add(EncodingForWire(b)); return Task.CompletedTask; }
    private static string EncodingForWire(ArraySegment<byte> b) => System.Text.Encoding.UTF8.GetString(b);
}
internal static class Check
{
    internal static void That(bool condition, string message = "assertion") { if (!condition) throw new Exception(message); }
    internal static void Equal<T>(T expected, T actual) => That(EqualityComparer<T>.Default.Equals(expected, actual), $"expected {expected}, actual {actual}");
    internal static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(3);
        while (!condition()) { if (DateTime.UtcNow >= end) throw new Exception("condition timed out"); await Task.Delay(10); }
    }
    internal static void Missing<T>(VisualSyntheticResult<T> result) where T : class
    { Equal(404, result.StatusCode); That(result.Value is null); }
}
