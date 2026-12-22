using System.Text.Json;
using OwlAgents.Core.Audit;

namespace OwlAgents.Tests;

public sealed class AuditNestedToolTests
{
    [Theory]
    [InlineData("exec", "await tools.mcp__owl_agents__owl_agent_pool_wait_any({});", 1)]
    [InlineData("functions.exec", "tools.mcp__owl_agents__owl_agent_pool_wait_any({}); tools.mcp__other__read({});", 2)]
    [InlineData("functions.exec_command", "node -e 'tools.mcp__owl_agents__owl_agent_pool_wait_any({})'", 1)]
    [InlineData("exec", "tools.read({}); tools.mcp__owl_agents__owl_agent_pool_wait_any;", 0)]
    [InlineData("exec", "mcp__owl_agents__owl_agent_pool_wait_any({}); owl_agent_pool_wait_any", 0)]
    [InlineData("read", "tools.mcp__owl_agents__owl_agent_pool_wait_any({});", 0)]
    public async Task CodexExtractsOnlyMcpCallSyntaxInExecOrShell(string tool, string input, int count)
    {
        using var home = new AuditTestHome(false);
        home.Write("codex", "nested.jsonl", """
            {"type":"session_meta","payload":{"id":"nested"}}
            """ + "\n" + JsonSerializer.Serialize(new { type = "response_item", payload = new
            { type = "custom_tool_call", name = tool, call_id = "outer", input } }));
        var detail = await home.Service.SessionAsync("nested");
        var call = Assert.Single(detail.Events, e => e.Kind == "tool_call");
        Assert.Equal(tool, call.Tool);
        Assert.Equal(count, call.NestedTools.Count);
        Assert.All(call.NestedTools, n =>
        {
            Assert.Equal("heuristic", n.Confidence);
            Assert.Equal(call.Line, n.Evidence.Line);
            Assert.Equal(call.SourceFile, n.Evidence.SourceFile);
        });
        var stats = await home.Service.StatsAsync();
        Assert.Equal(1, stats.ToolCallCount);
        Assert.Equal(count, stats.NestedToolCallCount);
    }

    [Fact]
    public async Task LocalShellActionAndStructuredMessageCallsExtractNestedTools()
    {
        using var home = new AuditTestHome(false);
        home.Write("codex", "shapes.jsonl", """
            {"type":"session_meta","payload":{"id":"shapes"}}
            {"type":"response_item","payload":{"type":"local_shell_call","id":"shell","action":{"command":["node","-e","tools.mcp__server__read({});"]}}}
            {"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"toolCall","name":"exec","id":"block","arguments":{"code":"tools.mcp__server__read({});"}}]}}
            """);
        var search = await home.Service.SearchAsync(new() { Tool = "mcp__server__read" });
        Assert.Equal(2, search.Count);
        Assert.Contains(search.Events, e => e.Tool == "local_shell");
        Assert.All(search.Events, e => Assert.Single(e.NestedTools));
        var stats = await home.Service.StatsAsync();
        Assert.Equal(2, stats.ToolCallCount);
        Assert.Equal(2, stats.NestedToolCallCount);
    }

    [Theory]
    [InlineData("owl_agent_pool_wait_any")]
    [InlineData("MCP__OWL_AGENTS__OWL_AGENT_POOL_WAIT_ANY")]
    public async Task ShortAndFullNamesMatchSearchSessionsAndStatsWithoutInflatingExactCalls(string name)
    {
        using var home = new AuditTestHome(false);
        home.Write("codex", "nested.jsonl", """
            {"type":"session_meta","payload":{"id":"nested"}}
            {"type":"response_item","payload":{"type":"function_call","namespace":"functions","name":"exec","call_id":"outer","arguments":"{\"code\":\"await tools.mcp__owl_agents__owl_agent_pool_wait_any({}); tools.mcp__other__read({});\"}"}}
            {"type":"response_item","payload":{"type":"function_call_output","call_id":"outer","output":"done"}}
            """);
        var filter = new AuditFilter { Tool = name };
        var call = Assert.Single((await home.Service.SearchAsync(filter)).Events);
        Assert.Equal("functions.exec", call.Tool);
        Assert.Equal(2, call.NestedTools.Count);
        Assert.Single((await home.Service.SessionsAsync(filter)).Sessions);
        var stats = await home.Service.StatsAsync(filter);
        Assert.Equal(1, stats.ToolCallCount);
        Assert.Equal(1, stats.NestedToolCallCount);
        Assert.Equal(1, stats.NestedToolCalls["mcp__owl_agents__owl_agent_pool_wait_any"]);
        Assert.Single(stats.NestedToolCalls);
        Assert.Equal(2, (await home.Service.StatsAsync(new() { Tool = "functions.exec" })).NestedToolCallCount);
    }
}
