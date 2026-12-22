using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;
using Xunit;

namespace OwlAgents.VisualApi.Tests;

public sealed class VisualEndpointTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("not-a-boolean")]
    public async Task Default_or_invalid_flag_is_closed_even_with_populated_manager(string? flag)
    {
        await using var fixture = await Fixture.StartAsync(flag);
        fixture.Create("alice");
        using var snapshot = await fixture.JsonAsync("sessions", "alice");
        Assert.False(snapshot.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, snapshot.RootElement.GetProperty("version").GetInt64());
        foreach (var name in new[] { "workers", "runs", "windows", "tabs" })
            Assert.Empty(snapshot.RootElement.GetProperty(name).EnumerateArray());
        using var health = await fixture.JsonAsync("health", "alice");
        Assert.False(health.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(health.RootElement.GetProperty("capture").GetProperty("allowed").GetBoolean());
        Assert.False(health.RootElement.GetProperty("framesEnabled").GetBoolean());
        Assert.False(health.RootElement.GetProperty("ingestEnabled").GetBoolean());
    }

    [Fact]
    public async Task Enabled_flag_does_not_register_or_start_a_manager()
    {
        await using var fixture = await Fixture.StartAsync("true", registerManager: false);
        using var health = await fixture.JsonAsync("health", "alice");
        Assert.False(health.RootElement.GetProperty("enabled").GetBoolean());
        using var sessions = await fixture.JsonAsync("sessions", "alice");
        Assert.Empty(sessions.RootElement.GetProperty("tabs").EnumerateArray());
    }

    [Fact]
    public async Task Snapshot_uses_exact_string_owner_and_is_read_only_with_monotone_versions()
    {
        await using var fixture = await Fixture.StartAsync("true");
        var alice = fixture.Create("alice");
        var bob = fixture.Create("bob");
        using var first = await fixture.JsonAsync("sessions", "alice");
        var root = first.RootElement;
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(alice.RunId, root.GetProperty("runs")[0].GetProperty("runId").GetGuid());
        Assert.Single(root.GetProperty("runs").EnumerateArray());
        Assert.DoesNotContain(bob.RunId.ToString(), root.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var firstVersion = root.GetProperty("version").GetInt64();
        var previous = 0L;
        foreach (var array in new[] { "workers", "runs", "windows", "tabs" })
        {
            var version = root.GetProperty(array)[0].GetProperty("version").GetInt64();
            Assert.True(version > previous);
            previous = version;
        }
        using var repeat = await fixture.JsonAsync("sessions", "alice");
        Assert.Equal(root.GetRawText(), repeat.RootElement.GetRawText());
        var changed = fixture.Manager.TransitionRun("alice", Guid.NewGuid(), alice.RunId, VisualRunStatus.Open);
        Assert.True(changed.IsSuccess);
        using var next = await fixture.JsonAsync("sessions", "alice");
        Assert.True(next.RootElement.GetProperty("version").GetInt64() > firstVersion);
        using var empty = await fixture.JsonAsync("sessions", "ALICE");
        Assert.Empty(empty.RootElement.GetProperty("tabs").EnumerateArray());
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task No_websocket_or_mutation_surface_even_for_owner(string flag)
    {
        await using var fixture = await Fixture.StartAsync(flag);
        var run = fixture.Create("alice");
        var tab = fixture.Manager.Snapshot("alice").Tabs.Single().TabId;
        foreach (var owner in new[] { "alice", "bob" })
        foreach (var path in new[] { $"tabs/{tab}/frames", "tabs/missing/frames", "ingest" })
        {
            using var request = Fixture.Request(path, owner);
            request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
            request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
            request.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
            request.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        foreach (var path in new[] { $"runs/{run.RunId}/close-browser", $"runs/{run.RunId}/terminate-worker",
            $"runs/{run.RunId}/replay", $"tabs/{tab}/activate", $"tabs/{tab}/pause", $"tabs/{tab}/resume", $"tabs/{tab}/refresh" })
        {
            using var request = Fixture.Request(path, "alice", HttpMethod.Post);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Equal(VisualRunStatus.Opening, fixture.Manager.Snapshot("alice").Runs.Single().Status);
        var routes = fixture.App.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        Assert.Equal(3, routes.Count);
        Assert.All(routes, endpoint => Assert.Contains(endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>(),
            auth => auth.Policy == "AgentApi"));
    }

    [Fact]
    public async Task Metadata_is_closed_and_never_includes_raw_url_title_cdp_or_foreign_scope()
    {
        await using var fixture = await Fixture.StartAsync("true");
        var run = fixture.Create("alice");
        var observed = fixture.Manager.ObserveTab("alice", Guid.NewGuid(), new(run.RunId,
            run.BrowserEpoch, run.TargetId, run.BrowserContextId, run.LeaseId, run.Generation, VisualTabStatus.TwoFactor,
            "https://guest:secret@example.invalid/dashboard?token=private#name", CaptureRequested: true));
        Assert.True(observed.IsSuccess);
        using var snapshot = await fixture.JsonAsync("sessions", "alice");
        var text = snapshot.RootElement.GetRawText();
        foreach (var forbidden in new[] { "https:", "secret", "token", "private", "example.invalid", "title", "cdp", "bob" })
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("alice", snapshot.RootElement.GetProperty("ownerUserId").GetString());
        Assert.Equal("synthetic", snapshot.RootElement.GetProperty("workspaceId").GetString());
        Assert.Equal("AWAITING_2FA", snapshot.RootElement.GetProperty("runs")[0].GetProperty("reasonCode").GetString());
        var tab = snapshot.RootElement.GetProperty("tabs")[0];
        Assert.Equal(JsonValueKind.Null, tab.GetProperty("safeRoute").ValueKind);
        Assert.Equal("DENIED_CAPTURE", tab.GetProperty("streamState").GetString());
        Assert.False(tab.GetProperty("capture").GetProperty("allowed").GetBoolean());
        Assert.Equal("NONE", tab.GetProperty("capture").GetProperty("mode").GetString());
    }

    [Theory]
    [InlineData("health")]
    [InlineData("sessions")]
    public async Task Rest_metadata_is_no_store(string path)
    {
        await using var fixture = await Fixture.StartAsync();
        using var request = Fixture.Request(path, "alice");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("no-cache", response.Headers.Pragma.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Theory]
    [InlineData("health")]
    [InlineData("sessions")]
    [InlineData("events")]
    public async Task Real_policy_rejects_remote_anonymous_and_invalid_credentials(string path)
    {
        await using var fixture = await Fixture.StartAsync();
        using var request = Fixture.Request(path);
        request.Headers.Add("X-Test-Remote", "192.0.2.10");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var invalid = Fixture.Request(path);
        invalid.Headers.Authorization = new("Bearer", "invalid-synthetic-key");
        using var denied = await fixture.Client.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../foreign")]
    [InlineData("https://example.invalid")]
    public async Task Explicit_authorized_workspace_works_without_valid_default_and_absence_fails_closed(string? workspace)
    {
        await using var fixture = await Fixture.StartAsync("true", workspace: workspace);
        var own = fixture.Create("alice");
        var foreign = fixture.Create("alice", "different-workspace");
        using var snapshot = await fixture.JsonAsync("sessions?workspaceId=synthetic", "alice");
        Assert.True(snapshot.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("synthetic", snapshot.RootElement.GetProperty("workspaceId").GetString());
        foreach (var array in new[] { "workers", "runs", "windows", "tabs" })
            Assert.Single(snapshot.RootElement.GetProperty(array).EnumerateArray());
        Assert.Equal(own.RunId, snapshot.RootElement.GetProperty("runs")[0].GetProperty("runId").GetGuid());
        Assert.DoesNotContain(foreign.RunId.ToString(), snapshot.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        using var health = await fixture.JsonAsync("health?workspaceId=synthetic", "alice");
        Assert.True(health.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, health.RootElement.GetProperty("workers").GetInt32());

        // Only absence uses the default; an invalid default must not expose all of this owner.
        using var absent = await fixture.JsonAsync("sessions", "alice");
        Assert.False(absent.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("", absent.RootElement.GetProperty("workspaceId").GetString());
        Assert.Equal(0, absent.RootElement.GetProperty("version").GetInt64());
        foreach (var array in new[] { "workers", "runs", "windows", "tabs" })
            Assert.Empty(absent.RootElement.GetProperty(array).EnumerateArray());
        using var absentHealth = await fixture.JsonAsync("health", "alice");
        Assert.False(absentHealth.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, absentHealth.RootElement.GetProperty("workers").GetInt32());
    }

    [Fact]
    public async Task Workspace_without_explicit_server_authorization_fails_closed()
    {
        await using var fixture = await Fixture.StartAsync("true", authorizeWorkspace: false);
        fixture.Create("alice");
        using var snapshot = await fixture.JsonAsync("sessions?workspaceId=synthetic&ownerUserId=alice", "alice");
        Assert.False(snapshot.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("", snapshot.RootElement.GetProperty("workspaceId").GetString());
        Assert.Empty(snapshot.RootElement.GetProperty("workers").EnumerateArray());
        Assert.Empty(snapshot.RootElement.GetProperty("tabs").EnumerateArray());
        using var health = await fixture.JsonAsync("health", "alice");
        Assert.False(health.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, health.RootElement.GetProperty("workers").GetInt32());
    }

    [Fact]
    public async Task Explicit_workspace_without_grant_never_falls_back_to_authorized_default()
    {
        await using var fixture = await Fixture.StartAsync("true");
        var own = fixture.Create("alice");
        var foreign = fixture.Create("alice", "different-workspace");
        Assert.True(fixture.Manager.ObserveTab("alice", Guid.NewGuid(), new(foreign.RunId,
            foreign.BrowserEpoch, foreign.TargetId, foreign.BrowserContextId, foreign.LeaseId, foreign.Generation,
            VisualTabStatus.Running, "bookings")).IsSuccess);
        // Both absence and explicit authorized selection resolve the granted default scope.
        foreach (var path in new[] { "sessions", "sessions?workspaceId=synthetic" })
        {
            using var allowed = await fixture.JsonAsync(path, "alice");
            Assert.True(allowed.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("synthetic", allowed.RootElement.GetProperty("workspaceId").GetString());
            foreach (var array in new[] { "workers", "runs", "windows", "tabs" })
                Assert.Single(allowed.RootElement.GetProperty(array).EnumerateArray());
            Assert.Equal(own.RunId, allowed.RootElement.GetProperty("runs")[0].GetProperty("runId").GetGuid());
            Assert.DoesNotContain(foreign.RunId.ToString(), allowed.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        // Populated but ungranted, unknown, malformed and duplicate selectors all deny, never fallback.
        foreach (var selector in new[] { "different-workspace", "unknown-workspace", "", "..%2Fforeign",
            "synthetic&workspaceId=synthetic" })
        {
            using var denied = await fixture.JsonAsync("sessions?workspaceId=" + selector, "alice");
            Assert.False(denied.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("", denied.RootElement.GetProperty("workspaceId").GetString());
            Assert.Equal(0, denied.RootElement.GetProperty("version").GetInt64());
            foreach (var array in new[] { "workers", "runs", "windows", "tabs" })
                Assert.Empty(denied.RootElement.GetProperty(array).EnumerateArray());
            foreach (var run in new[] { own, foreign })
            foreach (var forbidden in new[] { run.RunId.ToString(), run.WorkerId.ToString(), run.WindowId.ToString(),
                run.BrowserEpoch, run.TargetId })
                Assert.DoesNotContain(forbidden, denied.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
            using var health = await fixture.JsonAsync("health?workspaceId=" + selector, "alice");
            Assert.False(health.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal(0, health.RootElement.GetProperty("workers").GetInt32());
            Assert.False(health.RootElement.GetProperty("capture").GetProperty("allowed").GetBoolean());
        }
    }

    [Fact]
    public async Task Caller_identity_cannot_be_overridden_by_query_or_get_body()
    {
        await using var fixture = await Fixture.StartAsync("true");
        var own = fixture.Create("alice");
        var foreign = fixture.Create("bob");
        using var request = Fixture.Request("sessions?owner=bob&ownerUserId=bob&runId=" + foreign.RunId, "alice");
        request.Content = new StringContent("{\"owner\":\"bob\",\"ownerUserId\":\"bob\"}", System.Text.Encoding.UTF8, "application/json");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var snapshot = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Single(snapshot.RootElement.GetProperty("runs").EnumerateArray());
        Assert.Equal(own.RunId, snapshot.RootElement.GetProperty("runs")[0].GetProperty("runId").GetGuid());
        Assert.DoesNotContain(foreign.WorkerId.ToString(), snapshot.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        using var health = await fixture.JsonAsync("health?owner=bob&ownerUserId=bob", "nobody");
        Assert.Equal(0, health.RootElement.GetProperty("workers").GetInt32());
    }

    [Fact]
    public async Task Visual_metadata_rejects_anonymous_loopback_but_keeps_authenticated_owl_owner()
    {
        await using var fixture = await Fixture.StartAsync("true");
        var own = fixture.Create("owl");
        fixture.Create("alice");
        using var request = Fixture.Request("sessions");
        using var denied = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        // Generic agents may retain their legacy fallback; visual metadata requires a real caller.
        using var snapshot = await fixture.JsonAsync("sessions", "owl");
        Assert.Single(snapshot.RootElement.GetProperty("runs").EnumerateArray());
        Assert.Equal(own.RunId, snapshot.RootElement.GetProperty("runs")[0].GetProperty("runId").GetGuid());
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; set; }
        public required VisualSessionManager Manager { get; init; }
        public Action? OnStarting { get; set; }

        public static async Task<Fixture> StartAsync(string? flag = null, bool registerManager = true,
            int eventCapacity = 256, int maxSubscriptions = 128, string? workspace = "synthetic", bool authorizeWorkspace = true)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "VisualOfflineTests" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer(); // In-memory transport only: no listener, no network or active backend.
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Visual:Enabled"] = flag, ["Visual:WorkspaceId"] = workspace
            });
            if (authorizeWorkspace)
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Visual:Workspaces:synthetic:Owners:0"] = "alice",
                    ["Visual:Workspaces:synthetic:Owners:1"] = "bob",
                    ["Visual:Workspaces:synthetic:Owners:2"] = "owl"
                });
            var manager = new VisualSessionManager(new VisualSessionOptions
            {
                EnableSyntheticMetadata = true, EventCapacity = eventCapacity, MaxSubscriptions = maxSubscriptions
            });
            if (registerManager) builder.Services.AddSingleton<IVisualSessionManager>(manager);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
            builder.Services.AddAuthentication(AgentApiKeyHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, SyntheticAuthentication>(AgentApiKeyHandler.SchemeName, _ => { });
            builder.Services.AddAuthorizationBuilder().AddPolicy("AgentApi", policy =>
                policy.AddAuthenticationSchemes(AgentApiKeyHandler.SchemeName)
                    .RequireAssertion(context => AgentApiAuthorization.IsAllowed(context, true, true)));
            builder.Services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.ExcludedMimeTypes = ["text/event-stream"];
            });
            var app = builder.Build();
            var fixture = new Fixture { App = app, Client = null!, Manager = manager };
            app.UseResponseCompression();
            app.Use(async (http, next) =>
            {
                http.Connection.RemoteIpAddress = IPAddress.TryParse(http.Request.Headers["X-Test-Remote"], out var remote)
                    ? remote : IPAddress.Loopback;
                http.Response.OnStarting(() => { fixture.OnStarting?.Invoke(); return Task.CompletedTask; });
                await next(http);
            });
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapVisualSessionEndpoints();
            await app.StartAsync();
            fixture.Client = app.GetTestClient();
            fixture.Client.Timeout = TimeSpan.FromSeconds(30);
            return fixture;
        }

        public CreateVisualRun Create(string owner, string workspace = "synthetic")
        {
            var command = new CreateVisualRun(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1, workspace);
            Assert.True(Manager.CreateSyntheticRun(owner, Guid.NewGuid(), command).IsSuccess);
            return command;
        }

        public static HttpRequestMessage Request(string path, string? owner = null, HttpMethod? method = null)
        {
            var request = new HttpRequestMessage(method ?? HttpMethod.Get, "/api/v1/agents/visual/" + path);
            if (owner is not null) request.Headers.Add("X-Test-Owner", owner);
            return request;
        }

        public async Task<JsonDocument> JsonAsync(string path, string? owner = null)
        {
            using var request = Request(path, owner);
            using var response = await Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    private sealed class SyntheticAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var owner = Request.Headers["X-Test-Owner"].ToString();
            if (owner.Length == 0)
                return Task.FromResult(Request.Headers.ContainsKey("Authorization") || Request.Headers.ContainsKey(AgentApiKeyHandler.ApiKeyHeader)
                    ? AuthenticateResult.Fail("Invalid synthetic credential") : AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([
                new Claim(AgentApiKeyHandler.OwnerClaim, owner),
                new Claim(AgentApiKeyHandler.ClientIdClaim, "synthetic-client")
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
