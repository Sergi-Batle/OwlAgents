using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using OwlAgents.Core.Models;

namespace OwlAgents.Tests;

public sealed class PeerMachineMcpTests
{
    [Theory(Timeout = 60_000)]
    [InlineData("macos-local", "PRIMARY")]
    [InlineData("PRIMARY", "macos-local")]
    public async Task StdioUsesTheTargetApiForCatalogStartAndFollowUp(string localId, string peerId)
    {
        await using var local = await Backend.Start(localId, 1);
        await using var peer = await Backend.Start(peerId, 42);
        const string unavailableId = "unavailable";
        using var home = new AuditTestHome(fixtures: false);
        var config = Path.Combine(home.Home, "mcp-peers.json");
        await File.WriteAllTextAsync(Path.Combine(home.Home, "peer.key"), peer.Key);
        await File.WriteAllTextAsync(Path.Combine(home.Home, "invalid.key"), "invalid-peer-credential");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [peerId] = new { apiUrl = peer.Url, apiKeyFile = "peer.key" },
            [unavailableId] = new { apiUrl = peer.Url, apiKeyFile = "invalid.key" }
        }));

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Peer routing test",
            Command = "dotnet",
            Arguments = [typeof(OwlAgents.Mcp.Program).Assembly.Location],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["OWLAGENTS_MCP_TRANSPORT"] = "stdio",
                ["OWLAGENTS_API_URL"] = local.Url,
                ["OWLAGENTS_API_KEY"] = local.Key,
                ["OWLAGENTS_MACHINE_ID"] = localId,
                ["OWLAGENTS_MCP_PEERS_FILE"] = config
            }
        });
        await using var client = await McpClient.CreateAsync(transport);

        async Task<JsonElement> Tool(string name, Dictionary<string, object?>? args = null)
        {
            var result = await client.CallToolAsync(name, args);
            Assert.False(result.IsError is true, JsonSerializer.Serialize(result.Content));
            return result.StructuredContent!.Value;
        }

        var machines = await Tool("owl_agent_machines");
        Assert.Equal(localId, machines.GetProperty("localMachineId").GetString());
        Assert.Equal(new[] { localId, peerId }, machines.GetProperty("machines").EnumerateArray()
            .Select(machine => machine.GetProperty("machineId").GetString()));
        Assert.Equal(unavailableId, machines.GetProperty("unavailablePeers")[0].GetString());

        var target = new Dictionary<string, object?> { ["machineId"] = peerId };
        var catalog = await Tool("owl_agent_list", new(target) { ["includePrompts"] = false });
        var agent = catalog.GetProperty("agents")[0].GetProperty("name").GetString();
        var workspaces = await Tool("owl_agent_workspaces", target);
        var workspaceId = workspaces.GetProperty("workspaces")[0].GetProperty("workspaceId").GetString();
        Assert.Equal(peerId + "-agent", agent);
        Assert.Equal(peerId + "-workspace", workspaceId);

        var start = await Tool("owl_agent_start", new(target)
            { ["agent"] = agent, ["workspaceId"] = workspaceId, ["prompt"] = "test", ["waitSeconds"] = 0 });
        var request = Assert.Single(peer.Starts);
        Assert.Equal(peerId, request.MachineId);
        Assert.Equal(42, request.LlmTypeID);
        Assert.Equal(workspaceId, request.WorkspaceId);
        var session = start.GetProperty("session");
        Assert.Equal(peerId, session.GetProperty("machineId").GetString());
        var sessionId = session.GetProperty("internalSessionId").GetString();
        var output = await Tool("owl_agent_wait", new(target)
            { ["internalSessionId"] = sessionId, ["requireProgress"] = false });
        Assert.Equal(sessionId, output.GetProperty("session").GetProperty("internalSessionId").GetString());

        var mixed = await client.CallToolAsync("owl_agent_pool_start", new Dictionary<string, object?>
        {
            ["members"] = new object[]
            {
                new { memberId = "local", machineId = localId, agent = localId + "-agent", workspaceId = localId + "-workspace", prompt = "test" },
                new { memberId = "peer", machineId = peerId, agent, workspaceId, prompt = "test" }
            }
        });
        Assert.True(mixed.IsError);
        Assert.Single(peer.Starts);
        Assert.Empty(local.Starts);

        var rejected = await client.CallToolAsync("owl_agent_start", new Dictionary<string, object?>
        {
            ["machineId"] = unavailableId, ["agent"] = localId + "-agent",
            ["workspaceId"] = localId + "-workspace", ["prompt"] = "test"
        });
        Assert.True(rejected.IsError);
        Assert.Single(peer.Starts);
        Assert.Empty(local.Starts);

        var localStart = await Tool("owl_agent_start", new()
            { ["agent"] = localId + "-agent", ["workspaceId"] = localId + "-workspace", ["prompt"] = "test" });
        Assert.Equal(localId, localStart.GetProperty("session").GetProperty("machineId").GetString());
        Assert.Equal(localId, Assert.Single(local.Starts).MachineId);
    }

    private sealed class Backend(WebApplication app, string key, ConcurrentQueue<StartSessionRq> starts)
        : IAsyncDisposable
    {
        public string Url => app.Urls.Single();
        public string Key => key;
        public ConcurrentQueue<StartSessionRq> Starts => starts;

        public static async Task<Backend> Start(string machineId, int llmId)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var starts = new ConcurrentQueue<StartSessionRq>();
            var key = Guid.NewGuid().ToString("N");
            var session = new AgentSessionData
            {
                InternalSessionId = Guid.NewGuid().ToString("N"),
                MachineId = machineId,
                Status = AgentSessionStatus.Completed
            };
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers.Authorization != $"Bearer {key}")
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                else
                    await next(context);
            });
            app.MapGet("/api/v1/agents/machines", () => new GetMachinesRs(
                [new MachineData(MachineId: machineId, IsOnline: true, RuntimeAvailable: true)]));
            app.MapGet("/api/v1/agents/workspaces", () => new GetAgentWorkspacesRs(
                [new AgentWorkspaceData(WorkspaceId: machineId + "-workspace")]));
            app.MapPost("/api/agents/configs/search", () => new GetAgentConfigsRs(
                [new AgentConfigData { AgentConfigID = 1, LlmTypeID = llmId, Name = machineId + "-agent", ProviderKey = "pi" }]));
            app.MapPost("/api/v1/agents/sessions/start", (StartSessionRq request) =>
            {
                starts.Enqueue(request);
                return new StartSessionRs(session);
            });
            app.MapPost("/api/v1/agents/sessions/output", (GetSessionOutputRq request) =>
                new GetSessionOutputRs(Session: request.InternalSessionId == session.InternalSessionId ? session : null));
            await app.StartAsync();
            return new Backend(app, key, starts);
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}
