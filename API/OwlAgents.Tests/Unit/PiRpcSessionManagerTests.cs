using System.Text.Json;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PiRpcSessionManagerTests
{
    [Fact]
    public void QueuedPromptKeepsImagesAndCorrelationAndWorksForBusyRuntime()
    {
        using var doc = JsonDocument.Parse(PiRpcSessionManager.BuildPromptJson(
            [new AgentInputItemData { Type = "image", MimeType = "image/png", DataBase64 = "aGVsbG8=" }],
            requestId: "queued-1", streamingBehavior: "followUp"));
        Assert.Equal("followUp", doc.RootElement.GetProperty("streamingBehavior").GetString());
        Assert.Equal("queued-1", doc.RootElement.GetProperty("id").GetString());
        Assert.Single(doc.RootElement.GetProperty("images").EnumerateArray());
    }

    [Fact]
    public void ParseRetryLifecycleCarriesExhaustionAndSuccess()
    {
        Assert.Equal(PiEventKind.RetryStarted,
            PiRpcSessionManager.ParseEventLine("""{"type":"auto_retry_start","attempt":1}""")!.Kind);
        var failed = PiRpcSessionManager.ParseEventLine("""{"type":"auto_retry_end","success":false,"finalError":"fetch failed"}""")!;
        Assert.Equal(PiEventKind.RetryEnded, failed.Kind);
        Assert.False(failed.Succeeded);
        Assert.Equal("fetch failed", failed.Reason);
        Assert.True(PiRpcSessionManager.ParseEventLine("""{"type":"auto_retry_end","success":true}""")!.Succeeded);
    }

    [Theory]
    [InlineData("pi")]
    [InlineData("PI")]
    [InlineData(" pi ")]
    public void IsPiProvider_AcceptsPi(string provider)
        => Assert.True(PiRpcSessionManager.IsPiProvider(provider));

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("")]
    [InlineData(null)]
    public void IsPiProvider_RejectsOtherProviders(string? provider)
        => Assert.False(PiRpcSessionManager.IsPiProvider(provider));

    [Theory]
    [InlineData("off", "off")]
    [InlineData("minimal", "minimal")]
    [InlineData("HIGH", "high")]
    [InlineData("xhigh", "xhigh")]
    [InlineData("max", "max")]
    [InlineData("ultra", "max")]
    [InlineData("ultracode", "max")]
    [InlineData("bogus", null)]
    [InlineData(null, null)]
    public void MapThinkingLevel_MapsIds(string? thinking, string? expected)
        => Assert.Equal(expected, PiRpcSessionManager.MapThinkingLevel(thinking));

    [Fact]
    public void BuildArguments_StartShape()
    {
        var args = PiRpcSessionManager.BuildArguments("openai-codex/gpt-5.5", @"C:\dir\s1", "TASK-1 Plan", resume: false);
        Assert.Equal(["--mode", "rpc", "--session-dir", @"C:\dir\s1", "-n", "TASK-1 Plan",
            "--model", "openai-codex/gpt-5.5"], args);
    }

    [Fact]
    public void BuildArguments_HasNoReadOnlyToolFilter()
    {
        var args = PiRpcSessionManager.BuildArguments("m", @"C:\dir\s1", title: null, resume: false);
        Assert.Equal(["--mode", "rpc", "--session-dir", @"C:\dir\s1", "--model", "m"], args);
    }

    [Fact]
    public void BuildArguments_RuntimeGuardLoadsAsExtension()
    {
        var args = PiRpcSessionManager.BuildArguments("xai/grok-4.6", @"C:\dir\s1", title: null,
            resume: false, runtimeGuardPath: @"C:\app\pi-runtime\owl-pi-runtime-guard.ts");
        Assert.Equal(["--mode", "rpc", "--session-dir", @"C:\dir\s1", "--extension",
            @"C:\app\pi-runtime\owl-pi-runtime-guard.ts", "--model", "xai/grok-4.6"], args);
    }

    [Fact]
    public void BuildArguments_ResumeAppendsContinue()
    {
        var args = PiRpcSessionManager.BuildArguments(model: null, @"C:\dir\s1", title: null, resume: true);
        Assert.Equal(["--mode", "rpc", "--session-dir", @"C:\dir\s1", "--continue"], args);
    }

    [Fact]
    public void ComputeOutputId_WithTimestamp_IsStable()
    {
        var occurrences = new Dictionary<string, int>();
        var first = PiRpcSessionManager.ComputeOutputId("s1", 1784359981246, "pong", occurrences);
        var second = PiRpcSessionManager.ComputeOutputId("s1", 1784359981246, "pong", occurrences);
        Assert.Equal(first, second);
        Assert.StartsWith("pi:s1:1784359981246:", first);
        Assert.Empty(occurrences);
    }

    [Fact]
    public void ComputeOutputId_WithoutTimestamp_UsesOccurrenceSuffix()
    {
        var occurrences = new Dictionary<string, int>();
        var first = PiRpcSessionManager.ComputeOutputId("s1", null, "pong", occurrences);
        var second = PiRpcSessionManager.ComputeOutputId("s1", null, "pong", occurrences);
        Assert.EndsWith(":1", first);
        Assert.EndsWith(":2", second);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("""{"type":"agent_start"}""")]
    [InlineData("""{"type":"turn_start"}""")]
    public void ParseEventLine_TurnStarted(string line)
        => Assert.Equal(PiEventKind.TurnStarted, PiRpcSessionManager.ParseEventLine(line)!.Kind);

    [Theory]
    [InlineData("""{"type":"turn_end","message":{}}""")]
    [InlineData("""{"type":"agent_end","messages":[],"willRetry":false}""")]
    public void ParseEventLine_LowLevelCompletionDoesNotSettleTheSession(string line)
    {
        var evt = PiRpcSessionManager.ParseEventLine(line);
        Assert.True(evt is null || evt.Kind == PiEventKind.UsageRequested);
    }

    [Fact]
    public void ParseEventLine_AgentSettledEndsTheTurn()
        => Assert.Equal(PiEventKind.TurnEnded,
            PiRpcSessionManager.ParseEventLine("""{"type":"agent_settled"}""")!.Kind);

    [Fact]
    public void ParseEventLine_AssistantError_ExposesProviderFailure()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"message_end","message":{"role":"assistant","content":[],"stopReason":"error","errorMessage":"model unavailable","timestamp":1788423468169}}""");
        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.AssistantError, evt!.Kind);
        Assert.Equal("model unavailable", evt.Reason);
        Assert.Equal(1788423468169, evt.TimestampMs);
    }

    [Fact]
    public void ParseEventLine_AssistantMessageEnd_ConcatenatesTextBlocks()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"message_end","message":{"role":"assistant","timestamp":1784359985722,"content":[{"type":"text","text":"hola"},{"type":"thinking","thinking":"x"},{"type":"text","text":"adios"}]}}""");
        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.AssistantMessage, evt!.Kind);
        Assert.Equal("hola\nadios", evt.Text);
        Assert.Equal(1784359985722, evt.TimestampMs);
    }

    [Fact]
    public void ParseEventLine_UserMessageEnd_IsIgnored()
        => Assert.Null(PiRpcSessionManager.ParseEventLine(
            """{"type":"message_end","message":{"role":"user","content":[{"type":"text","text":"pregunta"}]}}"""));

    [Fact]
    public void ParseEventLine_FailedResponse()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"response","command":"prompt","success":false,"error":"boom"}""");
        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.CommandFailed, evt!.Kind);
        Assert.Equal("prompt", evt.Command);
        Assert.Equal("boom", evt.Reason);
    }

    [Fact]
    public void ParseEventLine_SuccessfulSetModelResponseKeepsCorrelationId()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"id":"model-1","type":"response","command":"set_model","success":true}""");
        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.CommandCompleted, evt!.Kind);
        Assert.Equal("set_model", evt.Command);
        Assert.Equal("model-1", evt.RequestId);
    }

    [Fact]
    public void ParseEventLine_SuccessfulCompactResponse()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"response","command":"compact","success":true}""");
        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.CommandCompleted, evt!.Kind);
        Assert.Equal("compact", evt.Command);
    }

    [Fact]
    public void ParseEventLine_FileToolStart_CapturesPathAndCallId()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"tool_execution_start","toolCallId":"c1","toolName":"write","args":{"path":"src/a.cs"}}""");

        Assert.Equal(PiEventKind.ToolStarted, evt!.Kind);
        Assert.Equal("c1", evt.ToolCallId);
        Assert.Equal("src/a.cs", evt.Path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParseEventLine_FileToolEnd_CapturesNativeDiffAndSuccess(bool success)
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"tool_execution_end","toolCallId":"c1","toolName":"edit","success":$SUCCESS$,"args":{"path":"src/a.cs"},"result":{"details":{"diff":"@@ -1 +1 @@\n-a\n+b"}}}"""
                .Replace("$SUCCESS$", success.ToString().ToLowerInvariant(), StringComparison.Ordinal));

        Assert.Equal(PiEventKind.ToolEnded, evt!.Kind);
        Assert.Equal(success, evt.Succeeded);
        Assert.Equal("@@ -1 +1 @@\n-a\n+b", evt.Diff);
    }

    [Fact]
    public void ParseEventLine_ToolEndWithoutName_IsKeptForCallIdCorrelation()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"tool_execution_end","toolCallId":"c1","success":true,"result":{}}""");

        Assert.Equal(PiEventKind.ToolEnded, evt!.Kind);
        Assert.Equal("c1", evt.ToolCallId);
    }

    [Fact]
    public void ParseEventLine_MessageUpdate_TextDelta()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"message_update","assistantMessageEvent":{"type":"text_delta","delta":"ho"}}""");
        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.MessageDelta, evt!.Kind);
        Assert.Equal("agent", evt.Stream);
        Assert.Equal("ho", evt.Text);
    }

    [Fact]
    public void ParseEventLine_BashToolStart_IsPublishedAsTool()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"tool_execution_start","toolCallId":"c1","toolName":"bash","args":{"command":"ls"}}""");
        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.ToolStarted, evt!.Kind);
        Assert.Equal("bash", evt.ToolName);
        Assert.Equal("c1", evt.ToolCallId);
    }

    [Theory]
    [InlineData("""{"type":"extension_ui_request","id":"x","method":"setWidget"}""")]
    [InlineData("""{"type":"queue_update","size":2}""")]
    [InlineData("no es json")]
    public void ParseEventLine_IgnoresIrrelevantEvents(string line)
        => Assert.Null(PiRpcSessionManager.ParseEventLine(line));

    // El acuse de un prompt es la UNICA prueba de que el turno llego al CLI: ignorarlo era lo que
    // dejaba arrancar sesiones sin encargo y sin que nadie se enterara.
    [Theory]
    [InlineData("prompt")]
    [InlineData("steer")]
    public void ParseEventLine_PromptAckCompletesItsRequest(string command)
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            $$"""{"type":"response","id":"owl-1","command":"{{command}}","success":true}""");

        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.CommandCompleted, evt!.Kind);
        Assert.Equal("owl-1", evt.RequestId);
        Assert.Equal(command, evt.Command);
    }

    [Fact]
    public void ParseEventLine_RejectedPromptCarriesPiError()
    {
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"response","id":"owl-1","command":"prompt","success":false,"error":"session busy"}""");

        Assert.NotNull(evt);
        Assert.Equal(PiEventKind.CommandFailed, evt!.Kind);
        Assert.Equal("owl-1", evt.RequestId);
        Assert.Equal("session busy", evt.Reason);
    }

    // Sin id, pi no puede correlacionar su response y el acuse nunca llega.
    [Theory]
    [InlineData("prompt")]
    [InlineData("steer")]
    public void BuildJson_CarriesTheRequestIdWhenOneIsGiven(string type)
    {
        var json = type == "prompt"
            ? PiRpcSessionManager.BuildPromptJson([], "hola", "owl-42")
            : PiRpcSessionManager.BuildSteerJson([], "hola", "owl-42");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("owl-42", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal(type, doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("hola", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public void BuildJson_Shapes()
    {
        using var prompt = JsonDocument.Parse(PiRpcSessionManager.BuildPromptJson("hola"));
        Assert.Equal("prompt", prompt.RootElement.GetProperty("type").GetString());
        Assert.Equal("hola", prompt.RootElement.GetProperty("message").GetString());

        using var steer = JsonDocument.Parse(PiRpcSessionManager.BuildSteerJson("cambia"));
        Assert.Equal("steer", steer.RootElement.GetProperty("type").GetString());

        using var abort = JsonDocument.Parse(PiRpcSessionManager.BuildAbortJson());
        Assert.Equal("abort", abort.RootElement.GetProperty("type").GetString());

        using var thinking = JsonDocument.Parse(PiRpcSessionManager.BuildSetThinkingLevelJson("max"));
        Assert.Equal("set_thinking_level", thinking.RootElement.GetProperty("type").GetString());
        Assert.Equal("max", thinking.RootElement.GetProperty("level").GetString());

        using var model = JsonDocument.Parse(PiRpcSessionManager.BuildSetModelJson(
            "github-copilot/claude-sonnet-5", "model-1"));
        Assert.Equal("model-1", model.RootElement.GetProperty("id").GetString());
        Assert.Equal("set_model", model.RootElement.GetProperty("type").GetString());
        Assert.Equal("github-copilot", model.RootElement.GetProperty("provider").GetString());
        Assert.Equal("claude-sonnet-5", model.RootElement.GetProperty("modelId").GetString());
    }

    [Fact]
    public void BuildPromptJson_RichImageUsesPiImagesArray()
    {
        using var doc = JsonDocument.Parse(PiRpcSessionManager.BuildPromptJson(
            [new AgentInputItemData { Type = "text", Text = "mira" },
             new AgentInputItemData { Type = "image", Name = "x.png", MimeType = "image/png", DataBase64 = "aGVsbG8=" }]));
        Assert.Equal("mira", doc.RootElement.GetProperty("message").GetString());
        var image = doc.RootElement.GetProperty("images")[0];
        Assert.Equal("image/png", image.GetProperty("mimeType").GetString());
        Assert.Equal("aGVsbG8=", image.GetProperty("data").GetString());
    }
}
