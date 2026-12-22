using System.Text.Json;
using ModelContextProtocol;
using OwlAgents.Core.Audit;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Services;
using OwlAgents.Mcp.Mcp;

namespace OwlAgents.Tests;

public sealed class AuditPaginationTests
{
    private static OwlTools Tools(AuditTestHome home) => new(new OwlAgentService(OwlOptions.FromEnvironment(), new FakeOwlApiClient()),
        new McpProfileService(new("missing.yaml", "missing.toml", "missing.toml")), home.Service);
    private static int WireBytes(object value) => JsonSerializer.SerializeToUtf8Bytes(value, McpJsonUtilities.DefaultOptions).Length;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BytePagesChainEveryEventExactlyOnceIncludingUnicodeAndLinkedResults(bool detail)
    {
        using var home = new AuditTestHome(false);
        var lines = new List<string> { """{"type":"session","id":"pages"}""" };
        for (var i = 0; i < 12; i++)
        {
            lines.Add(JsonSerializer.Serialize(new { type = "message", message = new { role = "assistant", content = new[] {
                new { type = "toolCall", name = "exec", id = "call-" + i, arguments = new { code = string.Concat(Enumerable.Repeat("漢😀\"", 700)) } } } } }));
            lines.Add(JsonSerializer.Serialize(new { type = "message", message = new { role = "toolResult", toolCallId = "call-" + i,
                toolName = "exec", isError = false, content = string.Concat(Enumerable.Repeat("é\n", 1500)) } }));
        }
        home.Write("pi", "pages.jsonl", string.Join("\n", lines));
        var all = detail ? (await home.Service.SessionAsync("pages", maxResponseBytes: 200000, maxTextLength: 0)).Events.Select(e => e.Id).ToArray() :
            (await home.Service.SearchAsync(new() { Limit = 1000, MaxTextLength = 0 })).Events.Select(e => e.Id).ToArray();
        var ids = new List<string>();
        var offset = 0;
        var tools = Tools(home);
        var byteCut = false;
        do
        {
            var result = detail ? await tools.AuditSession("pages", limit: 1000, offset: offset, maxResponseBytes: 24000) :
                await tools.AuditSearch(new() { Limit = 1000, Offset = offset, MaxResponseBytes = 24000 });
            Assert.True(WireBytes(result) <= 24000);
            var payload = result.StructuredContent!.Value;
            Assert.Equal(25, payload.GetProperty("totalMatched").GetInt32());
            var events = payload.GetProperty("events").EnumerateArray().ToArray();
            Assert.NotEmpty(events);
            ids.AddRange(events.Select(e => e.GetProperty("id").GetString()!));
            byteCut |= payload.GetProperty("truncatedByBytes").GetBoolean();
            var next = payload.GetProperty("nextOffset");
            if (next.ValueKind == JsonValueKind.Null) break;
            Assert.Equal(offset + events.Length, next.GetInt32());
            Assert.True(next.GetInt32() > offset);
            offset = next.GetInt32();
        } while (true);
        Assert.True(byteCut);
        Assert.Equal(all, ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task SessionsAlsoFitWithBoundedCoverageAndCorrectCursor()
    {
        using var home = new AuditTestHome(false);
        for (var i = 0; i < 15; i++) home.Write("pi", $"{i}.jsonl",
            JsonSerializer.Serialize(new { type = "session", id = $"session-{i}", cwd = new string('x', 500) }) + "\n{bad");
        var tools = Tools(home);
        var ids = new HashSet<string>();
        var offset = 0;
        while (true)
        {
            var result = await tools.AuditSessions(new() { Limit = 1000, Offset = offset, MaxResponseBytes = 4096 });
            Assert.True(WireBytes(result) <= 4096);
            var payload = result.StructuredContent!.Value;
            Assert.Equal(15, payload.GetProperty("totalMatched").GetInt32());
            Assert.Equal(15, payload.GetProperty("coverage").GetProperty("diagnosticCount").GetInt32());
            Assert.True(payload.GetProperty("truncatedByBytes").GetBoolean());
            foreach (var session in payload.GetProperty("sessions").EnumerateArray()) Assert.True(ids.Add(session.GetProperty("id").GetString()!));
            var next = payload.GetProperty("nextOffset");
            if (next.ValueKind == JsonValueKind.Null) break;
            Assert.True(next.GetInt32() > offset);
            offset = next.GetInt32();
        }
        Assert.Equal(15, ids.Count);
    }

    [Fact]
    public async Task MaxTextLengthAppliesToSearchAndLinkedCallsAndNeverSplitsSurrogates()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "text.jsonl", """
            {"type":"session","id":"text"}
            {"type":"message","message":{"role":"assistant","content":[{"type":"toolCall","name":"exec","id":"a","arguments":"abc😀tail-marker"}]}}
            {"type":"message","message":{"role":"toolResult","toolCallId":"a","toolName":"exec","content":"abc😀long"}}
            """);
        var result = await home.Service.SearchAsync(new() { Text = "tail-marker", MaxTextLength = 4 });
        var e = Assert.Single(result.Events);
        Assert.Equal("abc", e.Text);
        Assert.True(e.TextTruncated);
        var detail = await home.Service.SessionAsync("text", maxTextLength: 4);
        Assert.All(detail.Events.Where(e => e.Kind != "metadata"), e => Assert.Equal("abc", e.Text));
        Assert.All(detail.ToolCalls, c => { Assert.Equal("abc", c.Call!.Text); Assert.All(c.Results, r => Assert.Equal("abc", r.Text)); });
        Assert.All((await home.Service.SearchAsync(new() { MaxTextLength = 0 })).Events, e => Assert.Empty(e.Text));
    }

    [Fact]
    public async Task OversizedFirstEventShrinksTextAndIrreducibleEvidenceFailsRatherThanStalling()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "huge.jsonl", """{"type":"session","id":"huge"}""" + "\n" +
            JsonSerializer.Serialize(new { type = "message", message = new { role = "user", content = new string('漢', 16000) } }));
        var result = await Tools(home).AuditSearch(new() { Text = "漢", MaxResponseBytes = 4096 });
        Assert.True(WireBytes(result) <= 4096);
        Assert.True(result.StructuredContent!.Value.GetProperty("truncatedByBytes").GetBoolean());
        Assert.Equal(1, result.StructuredContent.Value.GetProperty("count").GetInt32());
        home.Write("codex", "evidence.jsonl", """{"type":"session_meta","payload":{"id":"evidence"}}""" + "\n" +
            JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "custom_tool_call", name = "exec", call_id = "many",
                input = string.Concat(Enumerable.Repeat("tools.mcp__server__read({});", 200)) } }));
        await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SearchAsync(new() { Tool = "exec", MaxResponseBytes = 4096 }));
    }

    [Theory]
    [InlineData(4095, 16000)]
    [InlineData(2000001, 16000)]
    [InlineData(4096, -1)]
    [InlineData(4096, 16001)]
    [InlineData(200001, 16000)]
    public async Task InvalidBudgetsAreRejectedAtServiceAndToolBoundaries(int bytes, int text)
    {
        using var home = new AuditTestHome(false);
        await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SearchAsync(new() { MaxResponseBytes = bytes, MaxTextLength = text }));
        await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SessionAsync("any", maxResponseBytes: bytes, maxTextLength: text));
        await Assert.ThrowsAsync<McpException>(() => Tools(home).AuditSessions(new() { MaxResponseBytes = bytes, MaxTextLength = text }));
    }

    [Fact]
    public async Task SessionLinksKeepFullStatusButMarkOutOfPageResultsPartial()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "links.jsonl", """
            {"type":"session","id":"links"}
            {"type":"message","message":{"role":"assistant","content":[{"type":"toolCall","name":"read","id":"link","arguments":"input"}]}}
            {"type":"message","message":{"role":"toolResult","toolCallId":"link","toolName":"read","isError":false,"content":"output"}}
            """);
        var first = await home.Service.SessionAsync("links", limit: 2);
        var call = Assert.Single(first.ToolCalls);
        Assert.Equal("succeeded", call.Status);
        Assert.True(call.ResultsPartial);
        Assert.Empty(call.Results);
        Assert.Equal(2, first.NextOffset);
        var second = await home.Service.SessionAsync("links", offset: first.NextOffset!.Value);
        call = Assert.Single(second.ToolCalls);
        Assert.False(call.ResultsPartial);
        Assert.Single(call.Results);
        Assert.NotNull(call.Call);
        Assert.Null(second.NextOffset);
    }

    [Fact]
    public async Task HostCapIsConfigurableAndAppliesWhenClientOmitsItsBudget()
    {
        using var home = new AuditTestHome(false);
        var service = new AuditService(new AuditOptions(home.Home, maxResponseBytes: 4096));
        Assert.Empty((await service.SearchAsync()).Events);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SearchAsync(new() { MaxResponseBytes = 4097 }));
        Assert.Throws<ArgumentException>(() => new AuditOptions(home.Home, maxResponseBytes: 4095));
    }
}
