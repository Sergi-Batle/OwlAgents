using ModelContextProtocol.Protocol;
using OwlAgents.Core.Audit;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Services;
using OwlAgents.Mcp.Mcp;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;

namespace OwlAgents.Tests;

public sealed class AuditUsageTests
{
    private const string Transcript = """
        {"type":"session","id":"usage-session","cwd":"C:/work","timestamp":"2026-10-01T09:00:00Z"}
        {"type":"message","id":"first","timestamp":"2026-10-01T09:01:00Z","message":{"role":"assistant","content":[{"type":"text","text":"first response TASK-909"},{"type":"thinking","thinking":"reason"},{"type":"toolCall","id":"read-1","name":"Read","arguments":{"path":"first.txt"}},{"type":"toolCall","id":"read-2","name":"Read","arguments":{"path":"second.txt"}}],"usage":{"input":100,"output":20,"cacheRead":30,"cacheWrite":5,"reasoning":7,"totalTokens":155,"cost":{"total":0.0123}}}}
        {"type":"message","id":"second","parentId":"first","timestamp":"2026-10-02T09:01:00Z","message":{"role":"assistant","content":[{"type":"text","text":"second response"}],"usage":{"input":50,"output":10,"cacheRead":0,"cacheWrite":0,"totalTokens":60}}}
        {"type":"message","id":"empty","parentId":"first","timestamp":"2026-10-03T09:01:00Z","message":{"role":"assistant","content":[],"usage":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0,"totalTokens":0,"cost":{"total":0}}}}
        """;

    [Fact]
    public async Task SessionUsageCoversAllResponsesAndBranchesIndependentOfEventPage()
    {
        using var home = new AuditTestHome(false);
        var file = home.Write("pi", "usage.jsonl", Transcript);
        var before = File.ReadAllBytes(file);
        var discovery = Assert.Single((await home.Service.SessionsAsync(new() { Provider = "pi" })).Sessions);
        Assert.Null(discovery.Usage); // Listing metadata still does not materialize events.
        var firstPage = await home.Service.SessionAsync(discovery.Id, limit: 1);
        Assert.Single(firstPage.Events);
        Assert.NotNull(firstPage.NextOffset);
        var expected = new AuditUsage
        {
            RecordCount = 3, CostRecordCount = 2, ReasoningRecordCount = 1,
            InputTokens = 150, OutputTokens = 30, CacheReadTokens = 30, CacheWriteTokens = 5,
            ReasoningTokens = 7, TotalTokens = 215, CostUsd = 0.0123m
        };
        Assert.Equal(expected, firstPage.Session.Usage);
        var lastPage = await home.Service.SessionAsync(discovery.Id, limit: 1, offset: firstPage.TotalMatched - 1);
        Assert.Equal(expected, lastPage.Session.Usage);
        Assert.Equal(expected, (await home.Service.StatsAsync(new() { Limit = 1, Offset = 100 })).Usage);
        Assert.Equal(before, File.ReadAllBytes(file));
        var text = AuditSummary.Describe(firstPage);
        Assert.Contains("input=150", text);
        Assert.Contains("costUsd=0.0123 (2/3 records)", text);
    }

    [Fact]
    public async Task StatsCountAMatchingNativeResponseOnceAndHonorDateToolAndTicketFilters()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "usage.jsonl", Transcript);
        var filters = new AuditFilter[]
        {
            new() { Provider = "pi", Tool = "read" },
            new() { Text = "first response" },
            new() { Ticket = "TASK-909" },
            new() { From = AuditFilter.ParseDate("2026-10-01T09:01:00Z"), To = AuditFilter.ParseDate("2026-10-01T09:01:00Z") }
        };
        foreach (var filter in filters)
        {
            var stats = await home.Service.StatsAsync(filter);
            Assert.Equal(1, stats.Usage!.RecordCount);
            Assert.Equal(100, stats.Usage.InputTokens);
            Assert.Equal(155, stats.Usage.TotalTokens); // Reasoning is not added to the provider total.
            Assert.Equal(0.0123m, stats.Usage.CostUsd);
        }
        var calls = await home.Service.SearchAsync(new() { Tool = "Read" });
        Assert.Equal(2, calls.Count);
        Assert.All(calls.Events, e => { Assert.Equal(1, e.Usage!.RecordCount); Assert.Equal(2, e.Line); });
        Assert.Null((await home.Service.StatsAsync(new() { Text = "not present" })).Usage);
    }

    [Fact]
    public async Task TotalsIncludeStandaloneUsageCompactionAndBranchSummaryRecords()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "operations.jsonl", """
            {"type":"session","id":"operations"}
            {"type":"usage","id":"warm","kind":"future-operation","usage":{"cacheRead":100,"totalTokens":100,"cost":{"total":0.001}}}
            {"type":"compaction","id":"compact","summary":"compacted","usage":{"input":20,"output":5,"totalTokens":25,"cost":{"total":0.002}}}
            {"type":"branch_summary","id":"branch","summary":"branched","usage":{"input":30,"output":10,"totalTokens":40,"cost":{"total":0.003}}}
            {"type":"custom","id":"not-usage","usage":{"input":9999}}
            {"type":"message","id":"user","message":{"role":"user","content":"not billable","usage":{"input":9999}}}
            """);
        var usage = (await home.Service.SessionAsync("operations")).Session.Usage!;
        Assert.Equal(3, usage.RecordCount);
        Assert.Equal(50, usage.InputTokens);
        Assert.Equal(15, usage.OutputTokens);
        Assert.Equal(100, usage.CacheReadTokens);
        Assert.Null(usage.CacheWriteTokens);
        Assert.Null(usage.ReasoningTokens);
        Assert.Equal(165, usage.TotalTokens);
        Assert.Equal(0.006m, usage.CostUsd);
    }

    [Fact]
    public async Task UnknownFieldsStayNullAndReportedZeroIsPreserved()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "partial.jsonl", """
            {"type":"session","id":"partial"}
            {"type":"message","message":{"role":"assistant","content":"unknown","usage":{"input":10}}}
            {"type":"message","message":{"role":"assistant","content":"zero","usage":{"output":0,"reasoning":0,"cost":{"total":0}}}}
            """);
        var result = await home.Service.SessionAsync("partial");
        var unknown = Assert.Single(result.Events, e => e.Text == "unknown").Usage!;
        Assert.Null(unknown.CostUsd);
        Assert.Null(unknown.ReasoningTokens);
        Assert.Null(unknown.TotalTokens);
        var total = result.Session.Usage!;
        Assert.Equal(2, total.RecordCount);
        Assert.Equal(1, total.CostRecordCount);
        Assert.Equal(1, total.ReasoningRecordCount);
        Assert.Equal(0m, total.CostUsd);
        Assert.Equal(0, total.OutputTokens);
        Assert.Equal(0, total.ReasoningTokens);
        Assert.Null(total.TotalTokens);
        Assert.Null(total.CacheReadTokens);
        Assert.Null(total.CacheWriteTokens);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("false")]
    [InlineData("{\"input\":-1,\"output\":1.5,\"cacheRead\":\"10\",\"cacheWrite\":9223372036854775808,\"reasoning\":-2,\"totalTokens\":{},\"cost\":{\"total\":-0.1}}")]
    [InlineData("{\"cost\":1}")]
    public async Task InvalidUsageReportsEvidenceWithoutLosingLaterValidRecords(string invalid)
    {
        using var home = new AuditTestHome(false);
        var file = home.Write("pi", "invalid.jsonl", "{\"type\":\"session\",\"id\":\"invalid\"}\n" +
            "{\"type\":\"message\",\"message\":{\"role\":\"assistant\",\"content\":\"invalid usage\",\"usage\":" + invalid + "}}\n" +
            "{\"type\":\"message\",\"message\":{\"role\":\"assistant\",\"content\":\"valid usage\",\"usage\":{\"input\":4,\"cost\":{\"total\":0.01}}}}");
        var result = await home.Service.SessionAsync("invalid");
        Assert.Equal(4, result.Session.Usage!.InputTokens);
        Assert.Equal(1, result.Session.Usage.RecordCount);
        Assert.Equal(0.01m, result.Session.Usage.CostUsd);
        var diagnostic = Assert.Single(result.Coverage.Diagnostics, d => d.Code == "invalid_usage");
        Assert.Equal(file, diagnostic.SourceFile);
        Assert.Equal(2, diagnostic.Line);
        Assert.Contains(result.Events, e => e.Text == "valid usage");
        // Cached reads must retain the same coverage evidence.
        Assert.Equal(result.Coverage.Diagnostics, (await home.Service.SessionAsync("invalid")).Coverage.Diagnostics);
    }

    [Fact]
    public async Task PartialMalformedUsageRetainsOnlyReportedValidFields()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "partial-invalid.jsonl", """
            {"type":"session","id":"partial-invalid"}
            {"type":"message","message":{"role":"assistant","content":"done","usage":{"input":-1,"output":6,"cost":{"total":"0.01"}}}}
            """);
        var result = await home.Service.SessionAsync("partial-invalid");
        Assert.Null(result.Session.Usage!.InputTokens);
        Assert.Null(result.Session.Usage.CostUsd);
        Assert.Equal(6, result.Session.Usage.OutputTokens);
        Assert.Contains(result.Coverage.Diagnostics, d => d.Code == "invalid_usage");
    }

    [Fact]
    public async Task MissingUsageAndOtherProvidersDoNotInventPiMetrics()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "none.jsonl", """
            {"type":"session","id":"none"}
            {"type":"message","message":{"role":"assistant","content":"none","usage":{}}}
            """);
        home.Write("claude", "claude.jsonl", """
            {"type":"assistant","sessionId":"claude","message":{"role":"assistant","content":"done","usage":{"input":999}}}
            """);
        home.Write("codex", "codex.jsonl", """
            {"type":"session_meta","payload":{"id":"codex"}}
            {"type":"response_item","payload":{"type":"message","role":"assistant","content":"done","usage":{"input":999}}}
            """);
        foreach (var session in new[] { "none", "claude", "codex" })
            Assert.Null((await home.Service.SessionAsync(session)).Session.Usage);
        var stats = await home.Service.StatsAsync();
        Assert.Null(stats.Usage);
        Assert.Contains("usage: unknown", AuditSummary.Describe(stats));
        Assert.DoesNotContain(stats.Coverage.Diagnostics, d => d.Code == "invalid_usage");
    }

    [Fact]
    public async Task ManagedPiUsageIsLinkedAndMcpSerializesUnknownMetricsAsNullWithoutApiCalls()
    {
        using var home = new AuditTestHome(false);
        const string internalId = "b439e58959344d13b8ed553e2394ef72";
        var root = Path.Combine(home.Home, "managed-pi");
        var directory = Path.Combine(root, internalId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "usage.jsonl"), Transcript);
        var api = new FakeOwlApiClient();
        var tools = new OwlTools(new OwlAgentService(OwlOptions.FromEnvironment(), api),
            new McpProfileService(new("missing.yaml", "missing.toml", "missing.toml")),
            new AuditService(new AuditOptions(home.Home, root)));
        var stats = await tools.AuditStats(new() { OwlManaged = true, InternalSessionId = internalId, Text = "second response" });
        var usage = stats.StructuredContent!.Value.GetProperty("usage");
        Assert.Equal("pi.transcript", usage.GetProperty("source").GetString());
        Assert.Equal(50, usage.GetProperty("inputTokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, usage.GetProperty("reasoningTokens").ValueKind);
        Assert.Equal(JsonValueKind.Null, usage.GetProperty("costUsd").ValueKind);
        var detail = await tools.AuditSession(internalId, limit: 1, maxResponseBytes: 4096);
        Assert.Equal(3, detail.StructuredContent!.Value.GetProperty("session").GetProperty("usage").GetProperty("recordCount").GetInt64());
        foreach (var (result, type) in new[] { (stats, typeof(AuditStatsResult)), (detail, typeof(AuditSessionResult)) })
        {
            var schema = OwlAgents.Mcp.Program.ToolJsonOptions.GetJsonSchemaAsNode(type);
            ToolMetadataTests.AssertRequiredPropertiesPresent(schema, JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!, schema, type.Name);
            Assert.Single(result.Content);
            Assert.Contains("usage pi.transcript", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        }
        Assert.Empty(api.Calls);
    }
}
