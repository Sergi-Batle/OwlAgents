using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OwlAgents.Core.Audit;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Services;
using OwlAgents.Mcp.Mcp;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Nodes;

namespace OwlAgents.Tests;

public sealed class AuditToolTests
{
    [Theory]
    [InlineData("owl_audit_sessions", typeof(AuditSessionsResult))]
    [InlineData("owl_audit_session", typeof(AuditSessionResult))]
    [InlineData("owl_audit_search", typeof(AuditSearchResult))]
    [InlineData("owl_audit_stats", typeof(AuditStatsResult))]
    public void ToolsExposeConciseTypedLocalContracts(string name, Type shape)
    {
        var method = typeof(OwlTools).GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == name);
        var attr = method.GetCustomAttribute<McpServerToolAttribute>()!;
        Assert.Equal(shape, attr.OutputSchemaType); Assert.True(attr.UseStructuredContent);
        Assert.True(attr.ReadOnly); Assert.True(attr.Idempotent); Assert.False(attr.Destructive); Assert.False(attr.OpenWorld);
        Assert.InRange(method.GetCustomAttribute<DescriptionAttribute>()!.Description.Length, 1, 180);
        Assert.NotNull(OwlAgents.Mcp.Program.ToolJsonOptions.GetJsonSchemaAsNode(shape)["properties"]);
    }

    [Fact]
    public async Task AllFourToolsReturnTypedStructuredContentAndNoApiRequests()
    {
        using var home = new AuditTestHome();
        var api = new FakeOwlApiClient();
        var tools = new OwlTools(new OwlAgentService(OwlOptions.FromEnvironment(), api),
            new McpProfileService(new("missing.yaml", "missing.toml", "missing.toml")), home.Service);
        var sessions = await tools.AuditSessions(new() { Provider = "pi", Limit = 1 });
        var id = sessions.StructuredContent!.Value.GetProperty("sessions")[0].GetProperty("id").GetString()!;
        var detail = await tools.AuditSession(id);
        var search = await tools.AuditSearch(new() { Skill = "pi-skill", Confidence = "strong", FailuresOnly = true });
        var stats = await tools.AuditStats(new() { Provider = "pi" });
        foreach (var result in new[] { sessions, detail, search, stats })
        {
            Assert.NotEqual(true, result.IsError); Assert.NotNull(result.StructuredContent);
            Assert.True(result.StructuredContent.Value.TryGetProperty("coverage", out _));
            Assert.Single(result.Content); Assert.IsType<TextContentBlock>(result.Content[0]);
        }
        foreach (var (result, type) in new[] { (sessions, typeof(AuditSessionsResult)), (detail, typeof(AuditSessionResult)),
            (search, typeof(AuditSearchResult)), (stats, typeof(AuditStatsResult)) })
        {
            var schema = OwlAgents.Mcp.Program.ToolJsonOptions.GetJsonSchemaAsNode(type);
            ToolMetadataTests.AssertRequiredPropertiesPresent(schema, JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!, schema, type.Name);
        }
        var skill = search.StructuredContent!.Value.GetProperty("events")[0].GetProperty("skills")[0];
        Assert.Equal("strong", skill.GetProperty("confidence").GetString());
        Assert.Equal("read_request", skill.GetProperty("basis").GetString());
        Assert.True(skill.GetProperty("evidence").GetProperty("line").GetInt64() > 0);
        Assert.Equal(1, stats.StructuredContent!.Value.GetProperty("failureCount").GetInt64());
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task InvalidMcpFiltersAreRecoverableAndDatesRequireTimezones()
    {
        using var home = new AuditTestHome(false);
        var tools = new OwlTools(new OwlAgentService(OwlOptions.FromEnvironment(), new FakeOwlApiClient()),
            new McpProfileService(new("missing.yaml", "missing.toml", "missing.toml")), home.Service);
        var error = await Assert.ThrowsAsync<McpException>(() => tools.AuditSearch(new() { From = "2026-10-01T00:00:00" }));
        Assert.Contains("timezone", error.Message);
        await Assert.ThrowsAsync<McpException>(() => tools.AuditSessions(new() { Provider = "grok" }));
        await Assert.ThrowsAsync<McpException>(() => tools.AuditSession("missing"));
    }

    [Fact]
    public async Task TicketSelectorFlowsThroughMcpSessionsSearchAndStats()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "mcp-tickets.jsonl", """
            {"type":"session","id":"mcp-tickets"}
            {"type":"message","message":{"role":"user","content":"Review TASK-909"}}
            {"type":"message","message":{"role":"user","content":"Review TASK-9090"}}
            """);
        var tools = new OwlTools(new OwlAgentService(OwlOptions.FromEnvironment(), new FakeOwlApiClient()),
            new McpProfileService(new("missing.yaml", "missing.toml", "missing.toml")), home.Service);
        var filter = new AuditToolFilter { Ticket = "TASK-909" };
        var sessions = await tools.AuditSessions(filter);
        var search = await tools.AuditSearch(filter);
        var stats = await tools.AuditStats(filter);
        Assert.Equal(1, sessions.StructuredContent!.Value.GetProperty("totalMatched").GetInt32());
        Assert.Equal(1, search.StructuredContent!.Value.GetProperty("totalMatched").GetInt32());
        var ticket = Assert.Single(stats.StructuredContent!.Value.GetProperty("tickets").EnumerateArray());
        Assert.Equal("TASK-909", ticket.GetProperty("ticket").GetString());
        Assert.Equal(1, ticket.GetProperty("eventCount").GetInt64());
    }

    [Fact]
    public async Task NestedToolSelectorAndRecoveredFailuresFlowThroughMcpContracts()
    {
        using var home = new AuditTestHome(false);
        home.Write("codex", "nested-mcp.jsonl", """
            {"type":"session_meta","payload":{"id":"nested-mcp"}}
            {"type":"response_item","payload":{"type":"custom_tool_call","name":"exec","call_id":"outer","input":"await tools.mcp__owl_agents__owl_agent_pool_wait_any({});"}}
            """);
        home.Write("pi", "recovered-mcp.jsonl", """
            {"type":"session","id":"recovered-mcp"}
            {"type":"provider_error","message":"fetch failed"}
            {"type":"message","message":{"role":"assistant","stopReason":"stop","content":"done"}}
            """);
        var tools = new OwlTools(new OwlAgentService(OwlOptions.FromEnvironment(), new FakeOwlApiClient()),
            new McpProfileService(new("missing.yaml", "missing.toml", "missing.toml")), home.Service);
        foreach (var name in new[] { "owl_agent_pool_wait_any", "mcp__owl_agents__owl_agent_pool_wait_any" })
        {
            var search = await tools.AuditSearch(new() { Tool = name });
            var e = Assert.Single(search.StructuredContent!.Value.GetProperty("events").EnumerateArray());
            Assert.Equal("heuristic", e.GetProperty("nestedTools")[0].GetProperty("confidence").GetString());
        }
        var hidden = await tools.AuditSearch(new() { Provider = "pi", FailuresOnly = true });
        Assert.Equal(0, hidden.StructuredContent!.Value.GetProperty("count").GetInt32());
        var included = await tools.AuditSearch(new() { Provider = "pi", FailuresOnly = true, IncludeRecovered = true });
        var recovered = Assert.Single(included.StructuredContent!.Value.GetProperty("events").EnumerateArray());
        Assert.True(recovered.GetProperty("recovered").GetBoolean());
        Assert.Equal(3, recovered.GetProperty("recoveredBySeq").GetInt64());
        var stats = await tools.AuditStats(new() { Provider = "pi" });
        Assert.Equal(0, stats.StructuredContent!.Value.GetProperty("failureCount").GetInt64());
        Assert.Equal(1, stats.StructuredContent!.Value.GetProperty("recoveredFailureCount").GetInt64());
    }

    [Fact]
    public void InputFilterSchemaContainsAllSearchSelectorsAndTypedPaging()
    {
        var schema = OwlAgents.Mcp.Program.ToolJsonOptions.GetJsonSchemaAsNode(typeof(AuditToolFilter));
        var p = schema["properties"]!;
        foreach (var key in new[] { "provider", "session", "cwd", "tool", "skill", "ticket", "text", "from", "to", "failuresOnly", "includeRecovered", "confidence", "limit", "offset", "maxResponseBytes", "maxTextLength" })
            Assert.NotNull(p[key]);
        static IEnumerable<string> Types(JsonNode node) => node is JsonArray a ? a.Select(n => n!.GetValue<string>()) : [node.GetValue<string>()];
        Assert.Contains("integer", Types(p["limit"]!["type"]!));
        Assert.Contains("boolean", Types(p["failuresOnly"]!["type"]!));
    }
}
