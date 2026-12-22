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
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.VisualEndToEnd.Tests;

// An entirely new host, not WebApplicationFactory<Program>. No product configuration/providers,
// hosted workers, database, browser, CDP, filesystem journal or non-loopback listener.
internal sealed class LoopbackFixture : IAsyncDisposable
{
    internal static readonly System.Collections.Concurrent.ConcurrentBag<string> BoundAddresses = [];
    internal required WebApplication App;
    internal required HttpClient Http;
    internal required Uri Address;
    internal required SyntheticVisualSocketBroker Broker;
    internal required VisualSessionManager Manager;
    private readonly System.Collections.Concurrent.ConcurrentBag<SocketPeer> _sockets = [];
    private readonly System.Collections.Concurrent.ConcurrentBag<SsePeer> _streams = [];
    internal IConfiguration Config => App.Configuration;

    internal static async Task<LoopbackFixture> Start(string environment = VisualSocketEndpoints.SyntheticEnvironment,
        bool socketFlag = true, bool brokerEnabled = true, bool metadataEnabled = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environment, Args = [], ContentRootPath = Path.GetTempPath()
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Visual:Enabled"] = metadataEnabled.ToString(),
            ["Visual:SyntheticSocketsEnabled"] = socketFlag.ToString(),
            ["Visual:WorkspaceId"] = "project-A",
            ["Visual:Workspaces:project-A:Owners:0"] = "alice",
            ["Visual:Workspaces:project-A:Owners:1"] = "bob",
            ["Visual:Workspaces:project-B:Owners:0"] = "alice",
            ["Visual:Workspaces:project-B:Owners:1"] = "bob"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var broker = new SyntheticVisualSocketBroker(new() { EnableSyntheticTransport = brokerEnabled });
        var manager = new VisualSessionManager(new() { EnableSyntheticMetadata = true, MaxWorkers = 8 });
        builder.Services.AddSingleton(broker);
        builder.Services.AddSingleton<IVisualSessionManager>(manager);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, SyntheticAuthentication>("fixture", _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("AgentApi", p =>
            p.AddAuthenticationSchemes("fixture").RequireAssertion(c => AgentApiAuthorization.IsAllowed(c, true, false))));
        var app = builder.Build();
        // Do not spoof RemoteIpAddress: Kestrel's actual loopback peer is tested.
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVisualSessionEndpoints();
        app.MapVisualSocketEndpoints();
        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        Check.That(addresses.Count == 1, "one fixture listener only");
        var address = new Uri(addresses.Single());
        Check.That(IPAddress.TryParse(address.Host, out var ip) && IPAddress.IsLoopback(ip) && address.Port > 0,
            "actual bound loopback ephemeral port");
        BoundAddresses.Add(address.ToString());
        return new() { App = app, Address = address, Broker = broker, Manager = manager,
            Http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(10) } };
    }

    internal static VisualSocketIdentity Identity(string owner = "alice", string workspace = "project-A") =>
        new(owner, workspace, Guid.NewGuid().ToString("D"), "epoch-" + Guid.NewGuid().ToString("N"), "target-" + Guid.NewGuid().ToString("N"));
    internal string Token(VisualSocketIdentity id, TimeSpan? ttl = null) => Broker.Provision(id, ttl ?? TimeSpan.FromSeconds(60));
    internal async Task<SocketPeer> Connect(string path, string? owner = "alice", string? origin = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        if (owner is not null) socket.Options.SetRequestHeader("Authorization", "Bearer " + owner);
        if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await socket.ConnectAsync(new UriBuilder(Address) { Scheme = "ws", Path = "/api/v1/agents/visual/" + path.Split('?')[0], Query = path.Contains('?') ? path[(path.IndexOf('?') + 1)..] : "" }.Uri, timeout.Token); }
        catch { socket.Dispose(); throw; }
        var peer = new SocketPeer(socket);
        _sockets.Add(peer);
        return peer;
    }
    internal static string ViewerPath(VisualSocketIdentity id) => $"tabs/{id.TabId}/frames?workspaceId={id.WorkspaceId}";
    internal async Task<SocketPeer> Hello(VisualSocketIdentity id, string token, string? caller = null, string? workspace = null)
    {
        var peer = await Connect("ingest?workspaceId=" + (workspace ?? id.WorkspaceId), caller ?? id.OwnerUserId);
        await peer.Json(new { op = "hello", token, runId = id.RunId, browserEpoch = id.BrowserEpoch, targetId = id.TargetId });
        return peer;
    }
    internal async Task<(VisualSocketIdentity Id, string Token, SocketPeer Producer, SocketPeer Viewer)> Ready(string owner = "alice", string workspace = "project-A", TimeSpan? ttl = null)
    {
        var id = Identity(owner, workspace);
        var token = Token(id, ttl);
        var producer = await Hello(id, token);
        await producer.Json(new { op = "state", status = "Running", ready = true, visible = true, focused = true, composited = true });
        await Check.Until(() => Broker.AuditSnapshot().Any(a => a.RunId == id.RunId && a.Code == "STATE_READY"));
        Broker.SetPermission(id, new(true, true, true));
        var viewer = await Connect(ViewerPath(id), owner);
        return (id, token, producer, viewer);
    }
    internal async Task<HttpResponseMessage> Request(string path, string? owner = "alice", HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, "/api/v1/agents/visual/" + path);
        if (owner is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }
    internal async Task<JsonDocument> Snapshot(string owner, string workspace)
    {
        using var response = await Request("sessions?workspaceId=" + workspace, owner);
        Check.Equal(HttpStatusCode.OK, response.StatusCode, "REST success");
        Check.That(response.Headers.CacheControl?.NoStore == true, "REST no-store");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
    internal async Task<SsePeer> Events(string owner, string workspace)
    {
        var response = await Request("events?workspaceId=" + workspace, owner);
        Check.Equal(HttpStatusCode.OK, response.StatusCode, "SSE status");
        Check.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType!, "SSE type");
        Check.That(response.Headers.CacheControl?.NoStore == true && response.Headers.GetValues("X-Accel-Buffering").Single() == "no" &&
            response.Content.Headers.ContentEncoding.Single() == "identity", "SSE unbuffered/no-store/identity");
        var peer = new SsePeer(response, await response.Content.ReadAsStreamAsync());
        _streams.Add(peer);
        return peer;
    }
    internal CreateVisualRun CreateMetadata(string owner, string workspace)
    {
        var command = new CreateVisualRun(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "meta-epoch-" + Guid.NewGuid().ToString("N"), "meta-target-" + Guid.NewGuid().ToString("N"),
            "meta-context-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1, workspace);
        Check.That(Manager.CreateSyntheticRun(owner, Guid.NewGuid(), command).IsSuccess, "CORE synthetic metadata created");
        return command;
    }
    public async ValueTask DisposeAsync()
    {
        foreach (var stream in _streams) await stream.DisposeAsync();
        foreach (var socket in _sockets) await socket.DisposeAsync();
        Http.Dispose();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await App.StopAsync(stop.Token);
        await App.DisposeAsync();
    }
}

// Emits exactly the production claim names; NOT the SQL-backed API-key handler.
internal sealed class SyntheticAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var value = Request.Headers.Authorization.ToString();
        if (value.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
        if (value is not ("Bearer alice" or "Bearer bob")) return Task.FromResult(AuthenticateResult.Fail("synthetic caller rejected"));
        var owner = value[7..];
        var identity = new ClaimsIdentity([new(AgentApiKeyHandler.OwnerClaim, owner), new(AgentApiKeyHandler.ClientIdClaim, "fixture-" + owner)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
