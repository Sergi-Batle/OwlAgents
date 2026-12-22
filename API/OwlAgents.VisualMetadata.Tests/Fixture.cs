using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.VisualMetadata.Tests;

internal sealed class Fixture : IAsyncDisposable
{
    internal readonly VisualSessionManager Core;
    internal readonly ReadOnlyManager ReadOnly;
    internal WebApplication App = null!;
    internal HttpClient Http = null!;
    internal Action<HttpContext>? Starting;
    internal Action<string>? AfterWrite;
    internal IConfiguration Config => App.Configuration;
    internal static readonly ConcurrentBag<object> Evidence = [];
    private Fixture(VisualSessionOptions options) { Core = new(options); ReadOnly = new(Core); }
    internal static async Task<Fixture> Start(string? flag = "true", bool registerManager = true,
        bool coreEnabled = true, bool requireApiKey = true, int eventCapacity = 256, int subscriptions = 16)
    {
        var f = new Fixture(new() { EnableSyntheticMetadata = coreEnabled, MaxWorkers = 8, EventCapacity = eventCapacity, MaxSubscriptions = subscriptions });
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "VisualMetadataOffline", ContentRootPath = Path.GetTempPath() });
        b.Configuration.Sources.Clear(); b.Logging.ClearProviders(); b.WebHost.UseTestServer();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Visual:Enabled"] = flag, ["Visual:WorkspaceId"] = "project-A",
            ["Visual:Workspaces:project-A:Owners:0"] = "alice", ["Visual:Workspaces:project-A:Owners:1"] = "bob", ["Visual:Workspaces:project-A:Owners:2"] = "owl",
            ["Visual:Workspaces:project-B:Owners:0"] = "alice", ["Visual:Workspaces:project-B:Owners:1"] = "bob" });
        if (registerManager) b.Services.AddSingleton<IVisualSessionManager>(f.ReadOnly);
        b.Services.AddHttpContextAccessor(); b.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
        b.Services.AddAuthentication("metadata-test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("metadata-test", _ => { });
        b.Services.AddAuthorization(o => o.AddPolicy("AgentApi", p => p.AddAuthenticationSchemes("metadata-test")
            .RequireAssertion(c => AgentApiAuthorization.IsAllowed(c, requireApiKey, true))));
        f.App = b.Build();
        f.App.Use(async (http, next) => {
            http.Connection.RemoteIpAddress = IPAddress.Loopback; // TestServer has no actual network peer.
            http.Response.OnStarting(() => { f.Starting?.Invoke(http); return Task.CompletedTask; });
            http.Response.Body = new WriteHook(http.Response.Body, text => f.AfterWrite?.Invoke(text));
            await next(http);
        });
        f.App.UseAuthentication(); f.App.UseAuthorization(); f.App.MapVisualSessionEndpoints();
        await f.App.StartAsync();
        f.Http = f.App.GetTestClient(); f.Http.Timeout = TimeSpan.FromSeconds(10);
        Check.That(f.App.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>() is TestServer, "in-memory server only, no Kestrel listener");
        return f;
    }
    internal CreateVisualRun Create(string owner = "alice", string workspace = "project-A")
    {
        var c = new CreateVisualRun(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "epoch-" + Guid.NewGuid().ToString("N"),
            "target-" + Guid.NewGuid().ToString("N"), "context-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1, workspace);
        Check.That(Core.CreateSyntheticRun(owner, Guid.NewGuid(), c).IsSuccess, "host-only synthetic metadata creation"); return c;
    }
    internal static HttpRequestMessage Request(string path, string? owner = "alice", string? identityMode = null)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/" + path);
        if (owner is not null) r.Headers.Authorization = new("Bearer", owner);
        if (identityMode is not null) r.Headers.Add("X-Fixture-Identity", identityMode);
        return r;
    }
    internal async Task<JsonElement> Snapshot(string owner = "alice", string workspace = "project-A")
    {
        using var req = Request("sessions?workspaceId=" + workspace, owner); using var res = await Http.SendAsync(req);
        Check.Equal(HttpStatusCode.OK, res.StatusCode, "snapshot HTTP 200");
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()); return json.RootElement.Clone();
    }
    internal async Task<Sse> Events(string owner = "alice", string workspace = "project-A", string? lastId = null)
    {
        using var r = Request("events?workspaceId=" + workspace, owner);
        if (lastId is not null) r.Headers.TryAddWithoutValidation("Last-Event-ID", lastId);
        var response = await Http.SendAsync(r, HttpCompletionOption.ResponseHeadersRead);
        Check.Equal(HttpStatusCode.OK, response.StatusCode, "events HTTP 200");
        return new(response);
    }
    public async ValueTask DisposeAsync() { Http.Dispose(); await App.DisposeAsync(); }

    private sealed class WriteHook(Stream inner, Action<string> after) : Stream
    {
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush(); public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override void Write(byte[] bytes, int off, int count) { inner.Write(bytes, off, count); after(Encoding.UTF8.GetString(bytes, off, count)); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        { await inner.WriteAsync(bytes, ct); after(Encoding.UTF8.GetString(bytes.Span)); }
        public override Task WriteAsync(byte[] bytes, int off, int count, CancellationToken ct) => WriteAsync(bytes.AsMemory(off, count), ct).AsTask();
        public override int Read(byte[] b, int off, int count) => throw new NotSupportedException();
        public override long Seek(long off, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long length) => throw new NotSupportedException();
    }
}

internal sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var bearer = Request.Headers.Authorization.ToString();
        if (!bearer.StartsWith("Bearer ")) return Task.FromResult(AuthenticateResult.NoResult());
        var owner = bearer[7..]; if (owner == "invalid") return Task.FromResult(AuthenticateResult.Fail("fixture denial"));
        var mode = Request.Headers["X-Fixture-Identity"].ToString();
        var claims = new List<Claim>();
        if (mode != "no-owner") claims.Add(new(AgentApiKeyHandler.OwnerClaim, owner));
        if (mode != "no-client") claims.Add(new(AgentApiKeyHandler.ClientIdClaim, mode == "empty-client" ? "" : "metadata-test"));
        if (mode == "duplicate-owner") claims.Add(new(AgentApiKeyHandler.OwnerClaim, "bob"));
        if (mode == "duplicate-client") claims.Add(new(AgentApiKeyHandler.ClientIdClaim, "second"));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, mode == "unauthenticated-claims" ? null : Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}

// This wrapper can only expose scoped reads/subscriptions. Any accidental global fallback or
// HTTP-domain mutation is a test failure, not a call into SQL/runtime or a permissive fake DTO.
internal sealed class ReadOnlyManager(VisualSessionManager core) : IVisualSessionManager
{
    internal readonly ConcurrentQueue<(string Owner, string Workspace)> Reads = new(), Subscriptions = new();
    internal Func<VisualScopedSessionsSnapshot, VisualScopedSessionsSnapshot>? Rewrite;
    public VisualScopedSessionsSnapshot SnapshotScoped(string owner, string workspace)
    { Reads.Enqueue((owner, workspace)); var s = core.SnapshotScoped(owner, workspace); return Rewrite?.Invoke(s) ?? s; }
    public VisualSessionSubscription SubscribeScoped(string owner, string workspace, long after = 0, Guid? generation = null)
    { Subscriptions.Enqueue((owner, workspace)); return core.SubscribeScoped(owner, workspace, after, generation); }
    public VisualChanges ChangesScoped(string owner, string workspace, long after) => core.ChangesScoped(owner, workspace, after);
    public VisualResult<VisualScopedRunDto> GetRunScoped(string owner, string workspace, Guid run) => core.GetRunScoped(owner, workspace, run);
    public VisualResult<VisualTabDto> GetTabScoped(string owner, string workspace, string tab) => core.GetTabScoped(owner, workspace, tab);
    private static Exception Denied() => new InvalidOperationException("unscoped/mutation access forbidden in metadata fixture");
    public VisualSessionsSnapshot Snapshot(string owner) => throw Denied();
    public VisualResult<VisualRunDto> GetRun(string owner, Guid run) => throw Denied();
    public VisualChanges Changes(string owner, long after) => throw Denied();
    public VisualSessionSubscription Subscribe(string owner, long after = 0, Guid? generation = null) => throw Denied();
    public VisualResult<VisualRunDto> CreateSyntheticRun(string owner, Guid key, CreateVisualRun command) => throw Denied();
    public VisualResult<VisualRunDto> ObserveTab(string owner, Guid key, ObserveVisualTab command) => throw Denied();
    public VisualResult<VisualRunDto> TransitionRun(string owner, Guid key, Guid run, VisualRunStatus status, VisualCloseEvidence? evidence = null) => throw Denied();
    public VisualResult<VisualRunDto> WorkerLost(string owner, Guid key, Guid run) => throw Denied();
    public VisualResult<VisualRunDto> ReportTargetPresence(string owner, Guid key, Guid run, bool present) => throw Denied();
}

internal sealed record Event(string Name, JsonElement Data);
internal sealed class Sse : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<Event> _events = Channel.CreateUnbounded<Event>();
    private readonly Task _pump;
    internal readonly List<string> Names = [];
    internal Sse(HttpResponseMessage response) { _response = response; _pump = Pump(); }
    internal async Task<Event> Next()
    { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4)); return await _events.Reader.ReadAsync(timeout.Token); }
    internal async Task EndWithoutEntities(int ms = 1500)
    {
        using var timeout = new CancellationTokenSource(ms);
        while (await _events.Reader.WaitToReadAsync(timeout.Token))
            while (_events.Reader.TryRead(out var item)) Check.That(item.Name is not ("worker" or "run" or "window" or "tab"), "revoked stream emits no queued identifiers");
    }
    private async Task Pump()
    {
        try
        {
            using var reader = new StreamReader(await _response.Content.ReadAsStreamAsync(_stop.Token));
            string name = "", data = "";
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (line.StartsWith("event: ")) name = line[7..];
                else if (line.StartsWith("data: ")) data = line[6..];
                else if (line.Length == 0 && name.Length > 0)
                {
                    using var doc = JsonDocument.Parse(data); Names.Add(name);
                    await _events.Writer.WriteAsync(new(name, doc.RootElement.Clone()), _stop.Token); name = data = "";
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally { _events.Writer.TryComplete(); }
    }
    public async ValueTask DisposeAsync() { _stop.Cancel(); _response.Dispose(); await _pump; _stop.Dispose(); }
}
internal static class Check
{
    internal static void That(bool yes, string message) { if (!yes) throw new InvalidOperationException(message); }
    internal static void Equal<T>(T expected, T actual, string message) => That(EqualityComparer<T>.Default.Equals(expected, actual), $"{message}: expected {expected}, got {actual}");
    internal static async Task Until(Func<bool> predicate)
    { var sw = System.Diagnostics.Stopwatch.StartNew(); while (!predicate()) { That(sw.ElapsedMilliseconds < 4000, "condition timed out"); await Task.Delay(10); } }
}
