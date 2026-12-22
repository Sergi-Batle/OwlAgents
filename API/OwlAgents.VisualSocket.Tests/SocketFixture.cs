using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.VisualSocket.Tests;

// Only this test executable starts a host. No product Program, SQL, listener, CDP or browser.
internal sealed class SocketFixture : IAsyncDisposable
{
    internal required WebApplication App;
    internal required SyntheticVisualSocketBroker Broker;
    internal required TestServer Server;
    internal required HttpClient Http;
    internal readonly List<WebSocket> Sockets = [];
    internal IConfiguration Config => App.Configuration;
    internal static async Task<SocketFixture> Start(bool map = true, bool enabled = true,
        string environment = VisualSocketEndpoints.SyntheticEnvironment, TimeProvider? time = null,
        bool requireKey = true, bool loopback = false, bool remote = false, bool? brokerEnabled = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment, Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Visual:Enabled"] = "true", ["Visual:SyntheticSocketsEnabled"] = enabled.ToString(),
            ["Visual:WorkspaceId"] = "project-A", ["Visual:Workspaces:project-A:Owners:0"] = "alice",
            ["Visual:Workspaces:project-A:Owners:1"] = "bob", ["Visual:Workspaces:project-A:Owners:2"] = "owl",
            ["Visual:Workspaces:project-B:Owners:0"] = "alice"
        });
        var broker = new SyntheticVisualSocketBroker(new() { EnableSyntheticTransport = brokerEnabled ?? enabled }, time);
        builder.Services.AddSingleton(broker);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("AgentApi", policy =>
            policy.AddAuthenticationSchemes("fixture").RequireAssertion(context =>
                AgentApiAuthorization.IsAllowed(context, requireKey, loopback))));
        var app = builder.Build();
        app.Use(async (http, next) => { http.Connection.RemoteIpAddress = remote ? IPAddress.Parse("192.0.2.1") : IPAddress.Loopback; await next(); });
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();
        if (map) app.MapVisualSocketEndpoints();
        await app.StartAsync();
        return new() { App = app, Broker = broker, Server = app.GetTestServer(), Http = app.GetTestClient() };
    }
    internal static VisualSocketIdentity Identity(string owner = "alice", string workspace = "project-A") =>
        new(owner, workspace, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
    internal string Provision(VisualSocketIdentity id, TimeSpan? ttl = null) => Broker.Provision(id, ttl ?? TimeSpan.FromMinutes(1));
    internal async Task<WebSocket> Connect(string path, string? principal = "alice")
    {
        var client = Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            if (principal is not null) request.Headers.Authorization = "Bearer " + principal;
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = await client.ConnectAsync(new Uri("ws://localhost/api/v1/agents/visual/" + path), timeout.Token);
        Sockets.Add(socket);
        return socket;
    }
    internal async Task<WebSocket> Producer(VisualSocketIdentity id, string token, bool ready = true, string? principal = "alice")
    {
        var ws = await Connect("ingest?workspaceId=" + id.WorkspaceId, principal);
        await Send(ws, new { op = "hello", token, runId = id.RunId, browserEpoch = id.BrowserEpoch, targetId = id.TargetId });
        if (ready)
        {
            await State(ws, "Running");
            await Until(() => Broker.AuditSnapshot().Any(a => a.RunId == id.RunId && a.Code == "STATE_READY"));
        }
        return ws;
    }
    internal async Task<(VisualSocketIdentity Id, WebSocket Producer, WebSocket Viewer)> Ready()
    {
        var id = Identity();
        var producer = await Producer(id, Provision(id));
        Broker.SetPermission(id, new(true, true, true));
        var viewer = await Connect("tabs/" + id.TabId + "/frames?workspaceId=" + id.WorkspaceId);
        return (id, producer, viewer);
    }
    internal static Task State(WebSocket ws, string status, bool ready = true) => Send(ws,
        new { op = "state", status, ready, visible = true, focused = true, composited = true });
    internal static Task Send(WebSocket ws, object value) => ws.SendAsync(
        new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(value)), WebSocketMessageType.Text, true, CancellationToken.None);
    internal static async Task<(WebSocketMessageType Type, byte[] Bytes)> Receive(WebSocket ws, int timeoutSeconds = 3)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var buffer = new byte[8192];
        using var output = new MemoryStream();
        do
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            output.Write(buffer, 0, result.Count);
            if (result.EndOfMessage || result.MessageType == WebSocketMessageType.Close) return (result.MessageType, output.ToArray());
        } while (true);
    }
    internal static async Task Until(Func<bool> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!check()) await Task.Delay(10, timeout.Token);
    }
    public async ValueTask DisposeAsync()
    {
        foreach (var socket in Sockets) { socket.Abort(); socket.Dispose(); }
        Http.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await App.StopAsync(timeout.Token);
        await App.DisposeAsync();
    }
}

// Synthetic authentication fixture, NOT AgentApiKeyHandler/SQL. It emits the real API claim names;
// production HttpAgentCallerContext and AgentApiAuthorization are exercised unchanged.
internal sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = Request.Headers.Authorization.ToString();
        if (token.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
        if (token is not ("Bearer alice" or "Bearer bob")) return Task.FromResult(AuthenticateResult.Fail("fixture denied"));
        var owner = token[7..];
        var identity = new ClaimsIdentity([new(AgentApiKeyHandler.OwnerClaim, owner), new(AgentApiKeyHandler.ClientIdClaim, "fixture-" + owner)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
internal sealed class FixtureClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now;
    internal void Advance(TimeSpan amount) => _now += amount;
}
