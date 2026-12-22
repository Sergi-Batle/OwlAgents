using System.Text.Json;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Grok;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class GrokAcpSessionManagerTests
{
    [Theory]
    [InlineData("grok")]
    [InlineData("GROK")]
    [InlineData(" grok ")]
    public void IsGrokProvider_AcceptsGrok(string provider)
        => Assert.True(GrokAcpSessionManager.IsGrokProvider(provider));

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("pi")]
    [InlineData("")]
    [InlineData(null)]
    public void IsGrokProvider_RejectsOtherProviders(string? provider)
        => Assert.False(GrokAcpSessionManager.IsGrokProvider(provider));

    [Theory]
    [InlineData("off", "low")]
    [InlineData("minimal", "low")]
    [InlineData("LOW", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("xhigh", "high")]
    [InlineData("max", "high")]
    [InlineData("ultracode", "high")]
    [InlineData("bogus", null)]
    [InlineData(null, null)]
    public void MapEffort_CollapsesToGrokLevels(string? thinking, string? expected)
        => Assert.Equal(expected, GrokAcpSessionManager.MapEffort(thinking));

    [Fact]
    public void BuildArguments_PutsAgentOptionsBeforeStdio()
    {
        var args = GrokAcpSessionManager.BuildArguments("grok-4.5", "high");
        Assert.Equal(["--no-auto-update", "agent", "--always-approve", "--model", "grok-4.5",
            "--effort", "high", "stdio"], args);
    }

    [Fact]
    public void BuildArguments_OmitsEmptyModelAndEffort()
    {
        var args = GrokAcpSessionManager.BuildArguments(model: null, effort: null);
        Assert.Equal(["--no-auto-update", "agent", "--always-approve", "stdio"], args);
    }

    [Fact]
    public void SelectAuthMethod_PrefersApiKeyWhenPresent()
        => Assert.Equal("xai.api_key",
            GrokAcpSessionManager.SelectAuthMethod(["xai.api_key", "cached_token"], hasApiKey: true));

    [Fact]
    public void SelectAuthMethod_FallsBackToCachedToken()
        => Assert.Equal("cached_token",
            GrokAcpSessionManager.SelectAuthMethod(["xai.api_key", "cached_token"], hasApiKey: false));

    [Fact]
    public void SelectAuthMethod_InteractiveOnly_IsNotUsable()
        => Assert.Null(GrokAcpSessionManager.SelectAuthMethod(["grok.com"], hasApiKey: true));

    [Fact]
    public void ParseRpcMessage_Result()
    {
        var message = GrokAcpSessionManager.ParseRpcMessage(
            """{"jsonrpc":"2.0","id":3,"result":{"sessionId":"s-1"}}""");
        Assert.NotNull(message);
        Assert.Equal(GrokRpcKind.Result, message!.Kind);
        Assert.Equal(3, message.Id);
        Assert.Equal("s-1", message.Payload.GetProperty("sessionId").GetString());
    }

    [Fact]
    public void ParseRpcMessage_Error()
    {
        var message = GrokAcpSessionManager.ParseRpcMessage(
            """{"jsonrpc":"2.0","id":7,"error":{"code":-32000,"message":"boom"}}""");
        Assert.NotNull(message);
        Assert.Equal(GrokRpcKind.Error, message!.Kind);
        Assert.Equal(7, message.Id);
        Assert.Equal("boom", message.ErrorMessage);
    }

    [Fact]
    public void ParseRpcMessage_Notification()
    {
        var message = GrokAcpSessionManager.ParseRpcMessage(
            """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s-1"}}""");
        Assert.NotNull(message);
        Assert.Equal(GrokRpcKind.Notification, message!.Kind);
        Assert.Null(message.Id);
        Assert.Equal("session/update", message.Method);
    }

    [Fact]
    public void ParseRpcMessage_AgentRequestKeepsId()
    {
        var message = GrokAcpSessionManager.ParseRpcMessage(
            """{"jsonrpc":"2.0","id":11,"method":"fs/read_text_file","params":{"path":"a.txt"}}""");
        Assert.NotNull(message);
        Assert.Equal(GrokRpcKind.Request, message!.Kind);
        Assert.Equal(11, message.Id);
        Assert.Equal("fs/read_text_file", message.Method);
    }

    [Theory]
    [InlineData("no es json")]
    [InlineData("")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"jsonrpc":"2.0","result":{}}""")]
    public void ParseRpcMessage_IgnoresUnusableLines(string line)
        => Assert.Null(GrokAcpSessionManager.ParseRpcMessage(line));

    [Fact]
    public void ParseSessionUpdate_AgentMessageChunk()
    {
        var update = ParseUpdate(
            """{"sessionId":"s-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"hola"}}}""");
        Assert.Equal(GrokUpdateKind.AgentMessageChunk, update.Kind);
        Assert.Equal("hola", update.Text);
    }

    [Fact]
    public void ParseSessionUpdate_AgentThoughtChunk_IsOwnKind()
    {
        var update = ParseUpdate(
            """{"sessionId":"s-1","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"mmm"}}}""");
        Assert.Equal(GrokUpdateKind.AgentThoughtChunk, update.Kind);
        Assert.Equal("mmm", update.Text);
    }

    [Theory]
    [InlineData("""{"sessionId":"s-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"image"}}}""")]
    [InlineData("""{"sessionId":"s-1"}""")]
    public void ParseSessionUpdate_OtherUpdatesCloseTheMessage(string parameters)
        => Assert.Equal(GrokUpdateKind.Other, ParseUpdate(parameters).Kind);

    [Fact]
    public void ParseSessionUpdate_ToolCall_CollectsIncrementalFileDiff()
    {
        var update = ParseUpdate(
            """{"sessionId":"s-1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"in_progress","content":[{"type":"diff","path":"src/a.cs","oldText":"a","newText":"b"}]}}""");

        Assert.Equal(GrokUpdateKind.ToolCall, update.Kind);
        Assert.Equal("t1", update.ToolCallId);
        Assert.False(update.Completed);
        var change = Assert.Single(update.Changes!);
        Assert.Equal("src/a.cs", change.Path);
        Assert.Equal("update", change.Kind);
        Assert.Contains("-a", change.Diff);
        Assert.Contains("+b", change.Diff);
    }

    [Fact]
    public void ParseSessionUpdate_CompletedToolCall_MayOmitRepeatedDiff()
    {
        var update = ParseUpdate(
            """{"sessionId":"s-1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed"}}""");

        Assert.Equal(GrokUpdateKind.ToolCall, update.Kind);
        Assert.True(update.Completed);
        Assert.Empty(update.Changes!);
    }

    [Fact]
    public void SelectPermissionOption_PrefersAllowAlways()
    {
        var optionId = SelectPermission(
            """{"options":[{"optionId":"o1","kind":"allow_once"},{"optionId":"o2","kind":"allow_always"},{"optionId":"o3","kind":"reject_once"}]}""");
        Assert.Equal("o2", optionId);
    }

    [Fact]
    public void SelectPermissionOption_FallsBackToAllowOnce()
        => Assert.Equal("o1", SelectPermission(
            """{"options":[{"optionId":"o1","kind":"allow_once"},{"optionId":"o3","kind":"reject_always"}]}"""));

    [Fact]
    public void SelectPermissionOption_NoAllowOption()
        => Assert.Null(SelectPermission("""{"options":[{"optionId":"o3","kind":"reject_once"}]}"""));

    [Fact]
    public void BuildJson_Shapes()
    {
        using var request = JsonDocument.Parse(
            GrokAcpSessionManager.BuildRequestJson(1, "session/new", new { cwd = @"C:\repo" }));
        Assert.Equal("2.0", request.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, request.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("session/new", request.RootElement.GetProperty("method").GetString());
        Assert.Equal(@"C:\repo", request.RootElement.GetProperty("params").GetProperty("cwd").GetString());

        using var cancel = JsonDocument.Parse(
            GrokAcpSessionManager.BuildNotificationJson("session/cancel", new { sessionId = "s-1" }));
        Assert.False(cancel.RootElement.TryGetProperty("id", out _));
        Assert.Equal("session/cancel", cancel.RootElement.GetProperty("method").GetString());

        using var result = JsonDocument.Parse(GrokAcpSessionManager.BuildResultJson(4, new { ok = true }));
        Assert.True(result.RootElement.GetProperty("result").GetProperty("ok").GetBoolean());

        using var error = JsonDocument.Parse(GrokAcpSessionManager.BuildErrorJson(5, -32601, "nope"));
        Assert.Equal(-32601, error.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        using var init = JsonDocument.Parse(
            JsonSerializer.Serialize(GrokAcpSessionManager.BuildInitializeParams()));
        Assert.Equal(1, init.RootElement.GetProperty("protocolVersion").GetInt32());
        var capabilities = init.RootElement.GetProperty("clientCapabilities");
        Assert.False(capabilities.GetProperty("terminal").GetBoolean());
        Assert.False(capabilities.GetProperty("fs").GetProperty("readTextFile").GetBoolean());
    }

    [Fact]
    public void ListNativeSummaries_UsesSessionFolderAndIgnoresOtherJsonl()
    {
        var root = CreateGrokSessions(out var sessionDirectory);
        try
        {
            var sessions = GrokAcpSessionManager.ListNativeSummaries(root, 10);

            var session = Assert.Single(sessions);
            Assert.Equal("01a08c27-28f8-7a80-8f32-7f3967987afd", session.ExternalSessionId);
            Assert.Equal(@"C:\work\Owl", session.Cwd);
            Assert.Equal("Arreglo del rail", session.Title);
            Assert.Equal("importa la sesion", session.Preview);
            Assert.Equal("grok", session.Provider);
            Assert.False(string.IsNullOrWhiteSpace(sessionDirectory));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ListNativeSummaries_FallsBackToFolderNames()
    {
        var root = CreateGrokSessions(out var sessionDirectory);
        try
        {
            File.WriteAllText(Path.Combine(sessionDirectory, "summary.json"), "{}");

            var session = Assert.Single(GrokAcpSessionManager.ListNativeSummaries(root, 10));
            Assert.Equal("01a08c27-28f8-7a80-8f32-7f3967987afd", session.ExternalSessionId);
            Assert.Equal(@"C:\work\Owl", session.Cwd);
            Assert.Null(session.Title);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ExtractUserPrompt_PrefersUserQueryOverInjectedContext()
    {
        const string text = """
            <user_info>
            OS Version: windows
            </user_info>

            <user_query>
            Implementa el item D-31
            </user_query>
            """;

        Assert.Equal("Implementa el item D-31", GrokAcpSessionManager.ExtractUserPrompt(text));
        Assert.Equal("hola", GrokAcpSessionManager.ExtractUserPrompt("<user_info>windows</user_info>\nhola"));
        Assert.Equal("", GrokAcpSessionManager.ExtractUserPrompt("<user_info>windows</user_info>"));
        Assert.Equal("", GrokAcpSessionManager.ExtractUserPrompt(null));
    }

    [Fact]
    public void FindTranscriptFiles_MatchesSessionFolder()
    {
        var root = CreateGrokSessions(out _);
        try
        {
            var file = Assert.Single(
                GrokAcpSessionManager.FindTranscriptFiles(root, "01a08c27-28f8-7a80-8f32-7f3967987afd"));
            Assert.Equal("chat_history.jsonl", Path.GetFileName(file));
            Assert.Empty(GrokAcpSessionManager.FindTranscriptFiles(root, "chat_history"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void MergeNativeVariants_KeepsCwdOfTheIndexedVariant()
    {
        var merged = GrokAcpSessionManager.MergeNativeVariants(
        [
            new NativeAgentSessionData
            {
                Provider = "grok",
                ExternalSessionId = "s-1",
                Cwd = @"C:\work\Owl",
                Title = "Titulo del indice",
                Preview = "preview del indice",
                UpdatedAt = new DateTime(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc)
            },
            new NativeAgentSessionData
            {
                Provider = "grok",
                ExternalSessionId = "s-1",
                Cwd = "",
                UpdatedAt = new DateTime(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc)
            }
        ]);

        Assert.Equal(@"C:\work\Owl", merged.Cwd);
        Assert.Equal("Titulo del indice", merged.Title);
        Assert.Equal("preview del indice", merged.Preview);
        Assert.Equal(new DateTime(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc), merged.UpdatedAt);
    }

    [Theory]
    [InlineData("C%3A%5Cwork%5COwl", @"C:\work\Owl")]
    [InlineData("C%3A%2Fwork%2FOwl", "C:/work/Owl")]
    [InlineData("sin-ruta", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void DecodeCwdDirectory_UnescapesGrokFolderNames(string? name, string expected)
        => Assert.Equal(expected, GrokAcpSessionManager.DecodeCwdDirectory(name));

    /// <summary>Arbol real de grok: &lt;root&gt;/&lt;cwd-codificado&gt;/&lt;id&gt;/summary.json.</summary>
    private static string CreateGrokSessions(out string sessionDirectory)
    {
        var root = Path.Combine(Path.GetTempPath(), "owl-grok-" + Guid.NewGuid().ToString("N"));
        var cwdDirectory = Path.Combine(root, "C%3A%5Cwork%5COwl");
        sessionDirectory = Path.Combine(cwdDirectory, "01a08c27-28f8-7a80-8f32-7f3967987afd");
        Directory.CreateDirectory(sessionDirectory);

        File.WriteAllText(Path.Combine(sessionDirectory, "summary.json"), """
            {
              "info": { "id": "01a08c27-28f8-7a80-8f32-7f3967987afd", "cwd": "C:\\work\\Owl" },
              "session_summary": "Arreglo del rail",
              "created_at": "2026-09-10T16:29:31.774962600Z",
              "updated_at": "2026-09-10T16:29:35.700980200Z"
            }
            """);
        File.WriteAllLines(Path.Combine(sessionDirectory, "chat_history.jsonl"),
        [
            """{"type":"system","content":"eres grok"}""",
            """{"type":"user","content":[{"type":"text","text":"importa la sesion"}]}"""
        ]);
        // Ficheros hermanos que NO son sesiones: antes salian como filas fantasma del rail.
        File.WriteAllText(Path.Combine(sessionDirectory, "rewind_points.jsonl"), """{"idx":1}""");
        File.WriteAllText(Path.Combine(cwdDirectory, "prompt_history.jsonl"), """{"text":"hola"}""");
        return root;
    }

    private static GrokUpdate ParseUpdate(string parameters)
    {
        using var doc = JsonDocument.Parse(parameters);
        return GrokAcpSessionManager.ParseSessionUpdate(doc.RootElement);
    }

    private static string? SelectPermission(string parameters)
    {
        using var doc = JsonDocument.Parse(parameters);
        return GrokAcpSessionManager.SelectPermissionOption(doc.RootElement);
    }
}
