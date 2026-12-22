using OwlAgents.Database.Infrastructure;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;
using OwlAgents.Database.Datas.Agents;
using Check = OwlAgents.VisualMetadata.Tests.Check;
using Sse = OwlAgents.VisualMetadata.Tests.Sse;

namespace OwlAgents.VisualReadOnlyAuth.Tests;

internal sealed class FakeKeyStore : IAgentApiKeyStore
{
    private readonly ConcurrentDictionary<string, AgentApiClientData> _rows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _perKey = new(StringComparer.Ordinal);
    internal int Opens, Reads, Touches, Disposals, ActiveSessions;
    internal bool PoisonTouch, FailRead, ReturnDisabled;
    internal Func<int, CancellationToken, Task>? BeforeRead;
    internal readonly ConcurrentBag<string> Secrets = [];
    internal string Issue(string owner, string? scopes = "visual.read, agents.read")
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)); Secrets.Add(secret);
        _rows[Hash(secret)] = new() { ClientId = Guid.NewGuid().ToString("D"), Name = "synthetic-client", OwnerUserId = owner,
            Scopes = scopes, IsEnabled = true };
        return secret;
    }
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal void Change(string secret, Action<AgentApiClientData> change)
    {
        var hash = Hash(secret); var copy = Copy(_rows[hash]); change(copy); _rows[hash] = copy;
    }
    internal void Disable(string secret) => Change(secret, c => c.IsEnabled = false);
    internal int KeyReads(string secret) => _perKey.TryGetValue(Hash(secret), out var n) ? n : 0;
    internal AgentApiClientData Client(string secret) => Copy(_rows[Hash(secret)]);
    private static AgentApiClientData Copy(AgentApiClientData c) => new() { ClientId = c.ClientId, Name = c.Name, OwnerUserId = c.OwnerUserId,
        Scopes = c.Scopes, IsEnabled = c.IsEnabled, CreatedAt = c.CreatedAt, LastSeenAt = c.LastSeenAt, RateLimitPerMinute = c.RateLimitPerMinute };
    public ValueTask<IAgentApiKeySession> OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Interlocked.Increment(ref Opens); Interlocked.Increment(ref ActiveSessions);
        return ValueTask.FromResult<IAgentApiKeySession>(new Session(this));
    }
    private sealed class Session(FakeKeyStore store) : IAgentApiKeySession
    {
        private int _disposed;
        public async Task<AgentApiClientData?> GetByTokenHashAsync(string hash, CancellationToken ct)
        {
            Check.That(hash.Length == 64 && hash.All(char.IsAsciiHexDigitLower), "original SHA256 hash lookup only");
            var n = Interlocked.Increment(ref store.Reads); store._perKey.AddOrUpdate(hash, 1, (_, old) => old + 1);
            if (store.BeforeRead is { } before) await before(n, ct);
            ct.ThrowIfCancellationRequested();
            if (store.FailRead) throw new IOException("synthetic SELECT failure");
            return store._rows.TryGetValue(hash, out var c) && (c.IsEnabled || store.ReturnDisabled) ? Copy(c) : null;
        }
        public Task TouchAsync(string id, DateTime seen, CancellationToken ct)
        {
            Interlocked.Increment(ref store.Touches);
            if (store.PoisonTouch) throw new InvalidOperationException("DML poison store: Touch attempted");
            foreach (var pair in store._rows.Where(p => p.Value.ClientId == id))
            { var c = Copy(pair.Value); c.LastSeenAt = seen; store._rows[pair.Key] = c; }
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            { Interlocked.Decrement(ref store.ActiveSessions); Interlocked.Increment(ref store.Disposals); }
            return ValueTask.CompletedTask;
        }
    }
}
internal sealed class PoisonSqlFactory : IAgentDbConnectionFactory
{
    internal int Opens;
    public Task<System.Data.Common.DbConnection> OpenAsync(CancellationToken ct = default)
    { Interlocked.Increment(ref Opens); throw new InvalidOperationException("REAL SQL FORBIDDEN in offline auth tests"); }
}

internal sealed class Fixture : IAsyncDisposable
{
    internal readonly FakeKeyStore Store = new();
    internal readonly PoisonSqlFactory Sql = new();
    internal readonly CapturedLogs Logs = new();
    internal readonly VisualSessionManager Core = new(new() { EnableSyntheticMetadata = true, MaxWorkers = 8 });
    internal WebApplication App = null!;
    internal HttpClient Http = null!;
    internal int ExpectedPoisonAttempts;
    internal Action<HttpContext>? Starting;
    internal Action<string>? AfterWrite;
    internal IConfiguration Config => App.Configuration;
    internal static readonly ConcurrentBag<object> Evidence = [];
    internal static async Task<Fixture> Start(bool mapMetadata = true, bool badOrdering = false, bool registerStore = true,
        bool requireApiKey = true, bool captureLogs = false)
    {
        var f = new Fixture();
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "VisualReadOnlyAuthOffline", ContentRootPath = Path.GetTempPath() });
        b.Configuration.Sources.Clear(); b.Logging.ClearProviders();
        if (captureLogs) { b.Logging.SetMinimumLevel(LogLevel.Trace); b.Logging.AddProvider(f.Logs); }
        b.WebHost.UseTestServer();
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Visual:Enabled"] = "true", ["Visual:WorkspaceId"] = "project-A",
            ["Visual:Workspaces:project-A:Owners:0"] = "alice", ["Visual:Workspaces:project-A:Owners:1"] = "bob", ["Visual:Workspaces:project-A:Owners:2"] = "owl",
            ["Visual:Workspaces:project-B:Owners:0"] = "alice", ["Visual:Workspaces:project-B:Owners:1"] = "bob" });
        b.Services.AddSingleton<IAgentDbConnectionFactory>(f.Sql); b.Services.AddSingleton<AgentApiClientDatabase>();
        if (registerStore) b.Services.AddSingleton<IAgentApiKeyStore>(f.Store);
        b.Services.AddSingleton<IVisualSessionManager>(f.Core);
        b.Services.AddHttpContextAccessor(); b.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
        // ACTUAL original scheme and ACTUAL original handler. Only its data store is fake.
        b.Services.AddAuthentication(AgentApiKeyHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, AgentApiKeyHandler>(AgentApiKeyHandler.SchemeName, _ => { });
        b.Services.AddAuthorization(o => o.AddPolicy("AgentApi", p => p.AddAuthenticationSchemes(AgentApiKeyHandler.SchemeName)
            .RequireAssertion(c => AgentApiAuthorization.IsAllowed(c, requireApiKey, true))));
        f.App = b.Build();
        f.App.Use(async (http, next) => {
            http.Connection.RemoteIpAddress = IPAddress.Loopback; // Virtual TestServer peer, not TCP evidence.
            http.Response.OnStarting(() => { f.Starting?.Invoke(http); return Task.CompletedTask; });
            http.Response.Body = new WriteHook(http.Response.Body, text => f.AfterWrite?.Invoke(text));
            await next(http);
        });
        if (badOrdering) { f.App.UseAuthentication(); f.App.UseRouting(); }
        else { f.App.UseRouting(); f.App.UseAuthentication(); }
        f.App.UseAuthorization();
        if (mapMetadata) f.App.MapVisualSessionEndpoints();
        else f.App.MapGet("/api/v1/agents/visual/sessions", () => Results.Ok(new { shouldNotAuthorize = true })).RequireAuthorization("AgentApi");
        foreach (var prefix in new[] { "/api/v1/agents", "/api/agents" })
            f.App.MapMethods(prefix + "/ordinary", ["GET", "POST"], (HttpContext h) => Results.Ok(new {
                owner = h.User.FindFirst(AgentApiKeyHandler.OwnerClaim)?.Value,
                client = h.User.FindFirst(AgentApiKeyHandler.ClientIdClaim)?.Value,
                scopes = h.User.FindAll(AgentApiKeyHandler.ScopeClaim).Select(c => c.Value).ToArray(),
                claimTypes = h.User.Claims.Select(c => c.Type).ToArray() })).RequireAuthorization("AgentApi");
        if (mapMetadata)
        {
            // Attempting to reuse the trusted marker on another endpoint MUST NOT exempt its Touch.
            var markerType = typeof(AgentApiKeyHandler).Assembly.GetType("OwlAgents.Api.Agents.VisualReadOnlyAuthentication")!;
            var marker = markerType.GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            f.App.MapGet("/api/v1/agents/not-visual", () => Results.Ok()).WithMetadata(marker).RequireAuthorization("AgentApi");
        }
        await f.App.StartAsync();
        f.Http = f.App.GetTestClient(); f.Http.Timeout = TimeSpan.FromSeconds(10);
        Check.That(f.App.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>() is TestServer, "no listener");
        var scheme = await f.App.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync(AgentApiKeyHandler.SchemeName);
        Check.That(scheme?.HandlerType == typeof(AgentApiKeyHandler), "not an alternate/synthetic auth handler");
        return f;
    }
    internal void Create(string owner = "alice", string workspace = "project-A")
    {
        var c = new CreateVisualRun(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "epoch-" + Guid.NewGuid().ToString("N"),
            "target-" + Guid.NewGuid().ToString("N"), "context-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1, workspace);
        Check.That(Core.CreateSyntheticRun(owner, Guid.NewGuid(), c).IsSuccess, "host-only fixture creation");
    }
    internal static HttpRequestMessage Request(string path, string? key, bool apiKey = false, HttpMethod? method = null)
    {
        var r = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (key is not null) { if (apiKey) r.Headers.Add(AgentApiKeyHandler.ApiKeyHeader, key); else r.Headers.Authorization = new("Bearer", key); }
        return r;
    }
    internal async Task<HttpResponseMessage> Send(string path, string? key, bool apiKey = false, HttpMethod? method = null)
    {
        using var r = Request(path, key, apiKey, method);
        return await Http.SendAsync(r, HttpCompletionOption.ResponseHeadersRead);
    }
    internal async Task<JsonElement> Snapshot(string key, string workspace = "project-A", bool apiKey = false)
    {
        using var res = await Send("/api/v1/agents/visual/sessions?workspaceId=" + workspace, key, apiKey);
        Check.Equal(HttpStatusCode.OK, res.StatusCode, "snapshot accepted original credential");
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()); return json.RootElement.Clone();
    }
    internal async Task<Sse> Events(string key, string workspace = "project-A")
    {
        var response = await Send("/api/v1/agents/visual/events?workspaceId=" + workspace, key);
        Check.Equal(HttpStatusCode.OK, response.StatusCode, "SSE original auth");
        return new(response);
    }
    public async ValueTask DisposeAsync()
    {
        Http.Dispose(); await App.DisposeAsync();
        Check.Equal(ExpectedPoisonAttempts, Sql.Opens, "poison guard: never open any real SQL connection");
        await Check.Until(() => Store.ActiveSessions == 0);
        Check.Equal(Store.Opens, Store.Disposals, "all fake store connections disposed");
        var text = string.Join('\n', Logs.Messages);
        foreach (var secret in Store.Secrets)
        { Check.That(!text.Contains(secret) && !text.Contains(FakeKeyStore.Hash(secret)), "no plaintext/hash credentials in logs"); }
    }
    private sealed class WriteHook(Stream inner, Action<string> after) : Stream
    {
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush(); public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override void Write(byte[] b, int off, int n) { inner.Write(b, off, n); after(Encoding.UTF8.GetString(b, off, n)); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default)
        { await inner.WriteAsync(b, ct); after(Encoding.UTF8.GetString(b.Span)); }
        public override Task WriteAsync(byte[] b, int off, int n, CancellationToken ct) => WriteAsync(b.AsMemory(off, n), ct).AsTask();
        public override int Read(byte[] b, int off, int n) => throw new NotSupportedException(); public override long Seek(long off, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long n) => throw new NotSupportedException();
    }
}
internal sealed class CapturedLogs : ILoggerProvider
{
    internal readonly ConcurrentQueue<string> Messages = new();
    public ILogger CreateLogger(string category) => new Sink(Messages);
    public void Dispose() { }
    private sealed class Sink(ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
            => messages.Enqueue(format(state, ex) + (ex is null ? "" : " " + ex));
    }
}
