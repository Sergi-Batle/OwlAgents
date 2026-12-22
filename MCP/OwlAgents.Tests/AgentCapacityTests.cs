using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;
using OwlAgents.Mcp.Mcp;

namespace OwlAgents.Tests;

public sealed class AgentCapacityTests
{
    private static OwlOptions Options() => new(new Uri("http://localhost:5081"), null,
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    [Fact]
    public async Task CapacityIsOneBatchedBackendRequest_WithPageAndWorkspaceFilters()
    {
        const string path = "api/v1/agents/capacity";
        var api = new FakeOwlApiClient().Enqueue(path, new GetAgentCapacityRs(Total: 201, Count: 50, NextOffset: 50, HasMore: true));
        var service = new OwlAgentService(Options(), api);
        var result = await service.GetCapacityAsync("owl", null, true, 50, 0, false, CancellationToken.None);
        Assert.Equal(201, result.Total);
        Assert.Single(api.Calls);
        var request = Assert.Single(api.BodiesOf<GetSessionsRq>(path));
        Assert.Equal("owl", request.WorkspaceId);
        Assert.False(request.IncludeContent);
        Assert.Equal(50, request.Limit);
        Assert.Null(request.MachineId);
    }

    [Fact]
    public async Task InvalidCapacityPageIsRejectedBeforeAnyRequest()
    {
        var api = new FakeOwlApiClient();
        var service = new OwlAgentService(Options(), api);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.GetCapacityAsync(null, null, false, 201, 0, false, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.GetCapacityAsync("owl", null, false, 50, 0, true, CancellationToken.None));
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task LimitsReadsCachedBackendObservations_WithoutStartingOrQueryingProvider()
    {
        const string path = "api/v1/agents/providers/limits";
        var api = new FakeOwlApiClient().Enqueue(path, new GetProviderLimitsRs([new("codex", Status: "unknown")]));
        var service = new OwlAgentService(Options(), api);
        var result = await service.GetProviderLimitsAsync(null, null, CancellationToken.None);
        Assert.Null(Assert.Single(result.Providers!).Windows);
        Assert.Single(api.Calls);
    }

    [Theory]
    [InlineData("owl_agent_capacity")]
    [InlineData("owl_agent_provider_limits")]
    public void CapacityToolsAreReadOnlyAndHaveAnOutputSchema(string name)
    {
        var tool = typeof(OwlTools).GetMethods().Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Single(a => a?.Name == name)!;
        Assert.True(tool.ReadOnly);
        Assert.False(tool.Destructive);
        Assert.True(tool.UseStructuredContent);
        Assert.NotNull(tool.OutputSchemaType);
    }

    [Fact]
    public void UsageContractReadsNewAndLegacyResponses()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var current = JsonSerializer.Deserialize<SessionUsageData>("""
            {"inputTokens":100,"counterKind":"snapshot","source":"pi.get_session_stats",
             "observedAt":"2026-10-18T12:00:00Z","freshness":"stale","totalTokens":500,"contextKind":"provider-context"}
            """, options)!;
        Assert.Equal("snapshot", current.CounterKind);
        Assert.Equal("stale", current.Freshness);
        Assert.Equal(500, current.TotalTokens);
        var old = JsonSerializer.Deserialize<SessionUsageData>("""{"inputTokens":100}""", options)!;
        Assert.Equal("delta", old.CounterKind);
        Assert.Equal("unknown", old.Freshness);
        Assert.Null(old.ContextPercent);
    }
}
