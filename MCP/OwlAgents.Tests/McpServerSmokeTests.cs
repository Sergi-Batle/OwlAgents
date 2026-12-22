using ModelContextProtocol.Client;
using OwlAgents.Mcp.Infrastructure;

namespace OwlAgents.Tests;

public sealed class McpServerSmokeTests
{
    [Fact(Timeout = 60_000)]
    public async Task StdioServerListsAllOwlTools()
    {
        var serverAssembly = Environment.GetEnvironmentVariable("OWL_SMOKE_SERVER_DLL")
            ?? typeof(OwlAgents.Mcp.Program).Assembly.Location;
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Owl smoke test",
            Command = "dotnet",
            Arguments = [serverAssembly]
        });
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        Assert.Equal(HostVersion.Version, client.ServerInfo.Version);
        Assert.Contains(HostVersion.Commit, client.ServerInfo.Version);

        // El orden de tools/list se fija a mano (MCP 2026-07-28 lo pide determinista) y el SDK no lo
        // conserva por si solo: la asercion es sobre la secuencia entera, no sobre la presencia.
        Assert.Equal(OwlToolOrder.Names, tools.Select(tool => tool.Name));
    }

    [Fact(Timeout = 60_000)]
    public async Task StdioAuditQueriesUseLocalFixturesWithUnreachableApi()
    {
        using var home = new AuditTestHome();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Local audit smoke test", Command = "dotnet",
            Arguments = [typeof(OwlAgents.Mcp.Program).Assembly.Location],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["OWLAGENTS_AUDIT_HOME"] = home.Home,
                ["OWLAGENTS_API_URL"] = "http://127.0.0.1:1"
            }
        });
        await using var client = await McpClient.CreateAsync(transport);
        var result = await client.CallToolAsync("owl_audit_search", new Dictionary<string, object?>
        {
            ["filter"] = new { provider = "pi", skill = "pi-skill", confidence = "strong" }
        });
        Assert.NotEqual(true, result.IsError);
        Assert.Equal(1, result.StructuredContent!.Value.GetProperty("count").GetInt32());
        Assert.Equal("pi-skill", result.StructuredContent.Value.GetProperty("events")[0].GetProperty("skills")[0].GetProperty("skill").GetString());
    }
}
