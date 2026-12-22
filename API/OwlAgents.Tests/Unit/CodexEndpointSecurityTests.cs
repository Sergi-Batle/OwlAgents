using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Codex;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Infrastructure;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class CodexEndpointSecurityTests
{
    public static TheoryData<string, string> Routes => new()
    {
        { "GET", "recent" }, { "POST", "own/load" }, { "GET", "own" },
        { "GET", "own/changes" }, { "GET", "own/file-changes" },
        { "POST", "own/send" }, { "POST", "own/stop" }
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryRouteChallengesBeforeInvokingManagerWithoutCredential(string verb, string route)
    {
        await using var host = await Host.Create();
        using var response = await host.Send(verb, route);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Manager.Calls);
        Assert.Equal(0, host.Db.OpenCount);
        Assert.Equal(0, host.Store.Reads);
    }

    [Theory]
    [InlineData("invalid", "127.0.0.1", 401)]
    [InlineData("disabled", "127.0.0.1", 401)]
    [InlineData("other-owner", "127.0.0.1", 403)]
    [InlineData("other-client", "127.0.0.1", 403)]
    [InlineData("local", "192.0.2.1", 403)]
    public async Task AuthenticatedIsNotEnoughAndForwardingCannotGrantHostAccess(string token, string peer, int status)
    {
        await using var host = await Host.Create();
        foreach (var (verb, route) in Routes.Select(row => ((string)row[0], (string)row[1])))
        {
            using var response = await host.Send(verb, route, token, peer);
            Assert.Equal(status, (int)response.StatusCode);
        }
        Assert.Empty(host.Manager.Calls);
        Assert.Equal(0, host.Db.OpenCount);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task TrustedLocalBearerUsesCorrectOwnerAndNeverInvokesForeignThread(string verb, string route)
    {
        await using var host = await Host.Create();
        using var allowed = await host.Send(verb, route, "local");
        Assert.True(allowed.IsSuccessStatusCode);
        Assert.Single(host.Manager.Calls);
        var ownership = host.Db.Commands.Where(c => c.CommandText.Contains("OwnerUserId <> @owner")).ToList();
        Assert.NotEmpty(ownership);
        Assert.All(ownership, command => Assert.Equal("owl", command.Value("@owner")));
        if (route == "recent")
        {
            var json = await allowed.Content.ReadAsStringAsync();
            Assert.Contains("unregistered", json);
            Assert.DoesNotContain("foreign", json);
        }
        else
        {
            host.Manager.Calls.Clear();
            using var denied = await host.Send(verb, route.Replace("own", "foreign"), "local");
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Empty(host.Manager.Calls);
        }
    }

    [Fact]
    public async Task SqlServerAuthenticatedClientCannotBrowseNativeStore()
    {
        await using var host = await Host.Create(localOnly: false);
        using var response = await host.Send("GET", "recent", "local");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(host.Manager.Calls);
    }

    private sealed class Host(WebApplication app, HttpClient client, RecordingAgentDb db,
        NativeCodexManager manager, FakeKeyStore store) : IAsyncDisposable
    {
        public RecordingAgentDb Db => db;
        public NativeCodexManager Manager => manager;
        public FakeKeyStore Store => store;
        public static async Task<Host> Create(bool localOnly = true)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseTestServer();
            var manager = NativeCodexManager.Create();
            var db = NativeSessionSecurityTests.Database();
            var store = new FakeKeyStore();
            builder.Services.Configure<AgentRuntimeOptions>(o => { o.LocalOnly = localOnly; o.RequireApiKey = true; });
            builder.Services.AddSingleton<ICodexAppServerSessionManager>(manager);
            builder.Services.AddSingleton<IAgentDbConnectionFactory>(db);
            builder.Services.AddSingleton<AgentSessionDatabase>();
            builder.Services.AddSingleton<AgentApiClientDatabase>();
            builder.Services.AddSingleton<IAgentApiKeyStore>(store);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddScoped<IAgentCallerContext, HttpAgentCallerContext>();
            builder.Services.AddAuthentication(AgentApiKeyHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, AgentApiKeyHandler>(AgentApiKeyHandler.SchemeName, _ => { });
            builder.Services.AddAuthorizationBuilder().AddPolicy(AgentSessionEndpoints.PolicyName, policy =>
                policy.AddAuthenticationSchemes(AgentApiKeyHandler.SchemeName).RequireAssertion(context =>
                    AgentApiAuthorization.IsAllowed(context, requireApiKey: true, allowAnonymousLoopback: false)));
            var app = builder.Build();
            app.Use((context, next) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers["Test-Peer"].FirstOrDefault() ?? "127.0.0.1");
                return next(context);
            });
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapCodexEndpoints();
            await app.StartAsync();
            return new Host(app, app.GetTestClient(), db, (NativeCodexManager)manager, store);
        }
        public Task<HttpResponseMessage> Send(string verb, string route, string? token = null, string peer = "127.0.0.1")
        {
            var request = new HttpRequestMessage(new HttpMethod(verb), "/api/v1/agents/codex/sessions/" + route);
            request.Headers.Add("Test-Peer", peer);
            request.Headers.Add("X-Forwarded-For", "127.0.0.1");
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (route.EndsWith("/send")) request.Content = JsonContent.Create(new { message = "offline test" });
            return client.SendAsync(request);
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); }
    }

    private sealed class FakeKeyStore : IAgentApiKeyStore, IAgentApiKeySession
    {
        public int Reads;
        public ValueTask<IAgentApiKeySession> OpenAsync(CancellationToken ct) => ValueTask.FromResult<IAgentApiKeySession>(this);
        public Task<AgentApiClientData?> GetByTokenHashAsync(string hash, CancellationToken ct)
        {
            Reads++;
            foreach (var token in new[] { "local", "other-owner", "other-client", "disabled" })
                if (hash == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))))
                    return Task.FromResult<AgentApiClientData?>(new AgentApiClientData
                    {
                        ClientId = token == "other-client" ? "cloud" : "macos-local",
                        OwnerUserId = token == "other-owner" ? "other" : "owl", Name = "offline",
                        IsEnabled = token != "disabled"
                    });
            return Task.FromResult<AgentApiClientData?>(null);
        }
        public Task TouchAsync(string clientId, DateTime at, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
