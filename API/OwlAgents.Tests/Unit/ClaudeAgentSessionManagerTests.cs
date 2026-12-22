using System.Text.Json;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Claude;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class ClaudeAgentSessionManagerTests
{
    [Theory]
    [InlineData("claude")]
    [InlineData("CLAUDE")]
    [InlineData(" claude ")]
    [InlineData("claude-code")]
    public void IsClaudeProvider_AcceptsClaudeAliases(string provider)
        => Assert.True(ClaudeAgentSessionManager.IsClaudeProvider(provider));

    [Theory]
    [InlineData("codex")]
    [InlineData("pi")]
    [InlineData("")]
    [InlineData(null)]
    public void IsClaudeProvider_RejectsOtherProviders(string? provider)
        => Assert.False(ClaudeAgentSessionManager.IsClaudeProvider(provider));

    [Theory]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("XHIGH", "xhigh")]
    [InlineData("max", "max")]
    [InlineData("ultracode", "max")]
    [InlineData("ultra", "max")]
    [InlineData("bogus", null)]
    [InlineData(null, null)]
    public void MapEffort_MapsLegacyIdsToCliValues(string? thinking, string? expected)
        => Assert.Equal(expected, ClaudeAgentSessionManager.MapEffort(thinking));

    [Fact]
    public void BuildArguments_BaseFlags()
    {
        var args = ClaudeAgentSessionManager.BuildArguments(model: null, effort: null, resumeSessionId: null);
        Assert.Equal(
        [
            "-p", "--input-format", "stream-json", "--output-format", "stream-json",
            "--verbose", "--include-partial-messages", "--permission-mode", "bypassPermissions",
            "--permission-prompt-tool", "stdio"
        ], args);
    }

    [Fact]
    public void BuildArguments_PromptToolCoexistsWithBypassPermissions()
    {
        var args = ClaudeAgentSessionManager.BuildArguments("claude-opus-4-8", "high", "sess-1");
        Assert.Equal(["--permission-mode", "bypassPermissions"], args.SkipWhile(a => a != "--permission-mode").Take(2));
        Assert.Equal(["--permission-prompt-tool", "stdio"], args.SkipWhile(a => a != "--permission-prompt-tool").Take(2));
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
        Assert.DoesNotContain("plan", args);
    }

    [Fact]
    public void BuildArguments_IgnoresLegacyPlanAndStaysUnrestricted()
    {
        var args = ClaudeAgentSessionManager.BuildArguments(model: null, effort: null, resumeSessionId: null);
        Assert.DoesNotContain("plan", args);
        Assert.Contains("bypassPermissions", args);
    }

    [Fact]
    public void BuildArguments_WithModelEffortAndResume()
    {
        var args = ClaudeAgentSessionManager.BuildArguments("claude-opus-4-8", "max", "abc123");
        Assert.Equal(["--model", "claude-opus-4-8"], args.SkipWhile(a => a != "--model").Take(2));
        Assert.Equal(["--effort", "max"], args.SkipWhile(a => a != "--effort").Take(2));
        Assert.Equal(["--resume", "abc123"], args.SkipWhile(a => a != "--resume").Take(2));
    }

    [Fact]
    public void BuildUserMessageJson_ShapeMatchesStreamJsonInput()
    {
        using var doc = JsonDocument.Parse(ClaudeAgentSessionManager.BuildUserMessageJson("hola\n\"mundo\""));
        var root = doc.RootElement;
        Assert.Equal("user", root.GetProperty("type").GetString());
        var message = root.GetProperty("message");
        Assert.Equal("user", message.GetProperty("role").GetString());
        var block = message.GetProperty("content")[0];
        Assert.Equal("text", block.GetProperty("type").GetString());
        Assert.Equal("hola\n\"mundo\"", block.GetProperty("text").GetString());
    }

    [Fact]
    public void BuildUserMessageJson_RichImageUsesAnthropicBase64Block()
    {
        using var doc = JsonDocument.Parse(ClaudeAgentSessionManager.BuildUserMessageJson(
            [new AgentInputItemData { Type = "image", MimeType = "image/png", DataBase64 = "aGVsbG8=" } ]));
        var source = doc.RootElement.GetProperty("message").GetProperty("content")[0].GetProperty("source");
        Assert.Equal("base64", source.GetProperty("type").GetString());
        Assert.Equal("image/png", source.GetProperty("media_type").GetString());
        Assert.Equal("aGVsbG8=", source.GetProperty("data").GetString());
    }

    [Fact]
    public void BuildInterruptJson_ShapeMatchesControlRequest()
    {
        using var doc = JsonDocument.Parse(ClaudeAgentSessionManager.BuildInterruptJson("req1"));
        var root = doc.RootElement;
        Assert.Equal("control_request", root.GetProperty("type").GetString());
        Assert.Equal("req1", root.GetProperty("request_id").GetString());
        Assert.Equal("interrupt", root.GetProperty("request").GetProperty("subtype").GetString());
    }

    [Fact]
    public void ParseEventLine_Init_ExtractsSessionId()
    {
        var evt = ClaudeAgentSessionManager.ParseEventLine(
            """{"type":"system","subtype":"init","session_id":"s-42","tools":[]}""");
        Assert.NotNull(evt);
        Assert.Equal(ClaudeEventKind.Init, evt!.Kind);
        Assert.Equal("s-42", evt.SessionId);
    }

    [Fact]
    public void ParseEventLine_Assistant_ExtractsTextBlocksIgnoringThinkingAndTools()
    {
        var evt = ClaudeAgentSessionManager.ParseEventLine(
            """
            {"type":"assistant","message":{"id":"msg1","content":[
                {"type":"thinking","thinking":"hmm"},
                {"type":"text","text":"hola"},
                {"type":"tool_use","id":"t1","name":"Bash"},
                {"type":"text","text":"adios"}]}}
            """.Replace("\r", "").Replace("\n", ""));
        Assert.NotNull(evt);
        Assert.Equal(ClaudeEventKind.Assistant, evt!.Kind);
        Assert.Equal("msg1", evt.MessageId);
        Assert.Equal(["hola", "adios"], evt.Texts);
    }

    [Fact]
    public void ParseEventLine_Assistant_ExtractsSupportedFileTools()
    {
        var evt = ClaudeAgentSessionManager.ParseEventLine(
            """{"type":"assistant","message":{"id":"msg1","content":[{"type":"tool_use","id":"t1","name":"Edit","input":{"file_path":"src/a.cs"}},{"type":"tool_use","id":"t2","name":"NotebookEdit","input":{"notebook_path":"notes.ipynb"}},{"type":"tool_use","id":"t3","name":"Bash","input":{"path":"ignored"}}]}}""");

        Assert.Equal(2, evt!.Tools!.Count);
        var tool = evt.Tools[0];
        Assert.Equal("t1", tool.Id);
        Assert.Equal("Edit", tool.Name);
        Assert.Equal("src/a.cs", tool.Path);
        Assert.Equal("notes.ipynb", evt.Tools[1].Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseEventLine_User_CorrelatesToolResultAndFailure(bool isError)
    {
        var evt = ClaudeAgentSessionManager.ParseEventLine(
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","is_error":$ERROR$}]}}"""
                .Replace("$ERROR$", isError.ToString().ToLowerInvariant(), StringComparison.Ordinal));

        var result = Assert.Single(evt!.Results!);
        Assert.Equal("t1", result.ToolUseId);
        Assert.Equal(!isError, result.Succeeded);
    }

    [Theory]
    [InlineData("""{"type":"result","subtype":"success","is_error":false,"result":"ok"}""", false)]
    [InlineData("""{"type":"result","subtype":"error_during_execution","is_error":true,"result":"boom"}""", true)]
    public void ParseEventLine_Result_ReportsError(string line, bool isError)
    {
        var evt = ClaudeAgentSessionManager.ParseEventLine(line);
        Assert.NotNull(evt);
        Assert.Equal(ClaudeEventKind.Result, evt!.Kind);
        Assert.Equal(isError, evt.IsError);
        if (isError) Assert.Equal("boom", evt.Reason);
    }

    [Fact]
    public void ParseEventLine_StreamEventIsDelta()
    {
        var evt = ClaudeAgentSessionManager.ParseEventLine(
            """{"type":"stream_event","event":{"type":"content_block_delta"}}""");
        Assert.Equal(ClaudeEventKind.Delta, evt!.Kind);
    }

    [Theory]
    [InlineData("no es json")]
    [InlineData("")]
    [InlineData("""{"type":"desconocido"}""")]
    public void ParseEventLine_IgnoresGarbageWithoutThrowing(string line)
        => Assert.Null(ClaudeAgentSessionManager.ParseEventLine(line));
}
