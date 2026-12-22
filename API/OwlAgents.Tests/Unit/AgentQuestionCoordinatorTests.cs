using System.Text.Json;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Claude;
using OwlAgents.Core.Services.Codex;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class AgentQuestionCoordinatorTests
{
    [Fact]
    public async Task AnswerCompletesTheSameNativeWait()
    {
        var coordinator = new AgentQuestionCoordinator();
        var lease = coordinator.Register(Sample("s1", "pi", "dlg-1"));
        Assert.True(lease.Created);
        Assert.Equal(AgentQuestionStates.Pending, lease.Question.State);

        var pending = coordinator.Answer("s1", new AnswerAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = lease.Question.QuestionRequestId,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Alpha"] }]
        });

        var delivery = await lease.Delivery.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(pending.Applied);
        Assert.True(pending.Replayable);
        Assert.Equal(AgentQuestionDeliveryKind.Answer, delivery.Kind);
        Assert.Equal("Alpha", delivery.Answers[0].Selected[0]);
        Assert.Empty(coordinator.List("s1", includeResolved: false));
    }

    [Fact]
    public void DuplicateRegisterDoesNotCreateASecondWaiter()
    {
        var coordinator = new AgentQuestionCoordinator();
        var first = coordinator.Register(Sample("s1", "codex", "9"));
        var second = coordinator.Register(Sample("s1", "codex", "9"));
        Assert.False(second.Created);
        Assert.Equal(first.Question.QuestionRequestId, second.Question.QuestionRequestId);
        Assert.Same(first.Delivery, second.Delivery);
    }

    [Fact]
    public async Task IdenticalAnswerIsIdempotentAndADifferentPayloadConflicts()
    {
        var coordinator = new AgentQuestionCoordinator();
        var id = coordinator.Register(Sample("s1", "claude", "req-1")).Question.QuestionRequestId;
        var answer = new AnswerAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = id,
            IdempotencyKey = "same",
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Alpha"] }]
        };
        Assert.True(coordinator.Answer("s1", answer).Applied);
        var again = coordinator.Answer("s1", answer);
        Assert.False(again.Applied);
        Assert.Equal("duplicate", again.Code);

        var conflict = Assert.Throws<AgentException>(() => coordinator.Answer("s1", new AnswerAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = id,
            IdempotencyKey = "same",
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Beta"] }]
        }));
        Assert.Equal(AgentErrorCodes.QuestionConflict, conflict.Code);
    }

    [Fact]
    public async Task CancelIsNativeAndDoesNotLookLikeAnAnswer()
    {
        var coordinator = new AgentQuestionCoordinator();
        var lease = coordinator.Register(Sample("s1", "pi", "dlg-2"));
        var result = coordinator.Cancel("s1", new CancelAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = lease.Question.QuestionRequestId
        });
        var delivery = await lease.Delivery;
        Assert.Equal(AgentQuestionStates.Cancelled, result.Question!.State);
        Assert.Equal(AgentQuestionDeliveryKind.Cancel, delivery.Kind);
        var repeat = coordinator.Cancel("s1", new CancelAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = lease.Question.QuestionRequestId
        });
        Assert.False(repeat.Applied);
        Assert.Equal("duplicate", repeat.Code);
    }

    [Fact]
    public async Task ProviderLossDoesNotReplayAFictionalCallback()
    {
        var coordinator = new AgentQuestionCoordinator();
        var lease = coordinator.Register(Sample("s1", "codex", "4"));
        coordinator.AbandonSession("s1", "codex app-server cerro stdout");
        var delivery = await lease.Delivery;
        Assert.Equal(AgentQuestionDeliveryKind.Lost, delivery.Kind);
        Assert.False(delivery.Replayable);
        var answer = coordinator.Answer("s1", new AnswerAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = lease.Question.QuestionRequestId,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Alpha"] }]
        });
        Assert.False(answer.Applied);
        Assert.False(answer.Replayable);
        Assert.Equal(AgentQuestionStates.ProviderLost, answer.Code);
        Assert.DoesNotContain("replay", answer.Note ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SecretAnswerIsNotReturnedInThePublicQuestion()
    {
        var coordinator = new AgentQuestionCoordinator();
        var registration = Sample("s1", "codex", "7");
        registration.Questions[0].Secret = true;
        registration.Questions[0].AllowFreeform = true;
        var lease = coordinator.Register(registration);
        coordinator.Answer("s1", new AnswerAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = lease.Question.QuestionRequestId,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Text = "s3cret-value" }]
        });
        var listed = JsonSerializer.Serialize(coordinator.List("s1", includeResolved: true));
        Assert.DoesNotContain("s3cret-value", listed);
        Assert.Contains("\"hasSecret\":true", listed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProvidersAndSessionsDoNotShareQuestionIds()
    {
        var coordinator = new AgentQuestionCoordinator();
        var pi = coordinator.Register(Sample("s1", "pi", "same"));
        var codex = coordinator.Register(Sample("s1", "codex", "same"));
        var other = coordinator.Register(Sample("s2", "pi", "same"));
        Assert.NotEqual(pi.Question.QuestionRequestId, codex.Question.QuestionRequestId);
        Assert.NotEqual(pi.Question.QuestionRequestId, other.Question.QuestionRequestId);
        Assert.Single(coordinator.List("s2", false));
        Assert.Equal(2, coordinator.List("s1", false).Count);
    }

    [Fact]
    public void InvalidOptionAndMissingAnswerAreRejected()
    {
        var coordinator = new AgentQuestionCoordinator();
        var id = coordinator.Register(Sample("s1", "pi", "dlg")).Question.QuestionRequestId;
        Assert.Throws<AgentException>(() => coordinator.Answer("s1", new AnswerAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = id,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0" }]
        }));
        Assert.Throws<AgentException>(() => coordinator.Answer("s1", new AnswerAgentQuestionRq
        {
            InternalSessionId = "s1",
            QuestionRequestId = id,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Nope"] }]
        }));
        Assert.Equal(AgentQuestionStates.Pending, coordinator.List("s1", false)[0].State);
    }

    private static AgentQuestionRegistration Sample(string session, string provider, string correlation) => new()
    {
        InternalSessionId = session,
        Provider = provider,
        CorrelationId = correlation,
        Method = "select",
        Questions =
        [
            new AgentQuestionItemData
            {
                QuestionId = "q0",
                Question = "Which?",
                Options =
                [
                    new AgentQuestionOptionData { Label = "Alpha" },
                    new AgentQuestionOptionData { Label = "Beta" }
                ]
            }
        ]
    };
}

public sealed class NativeQuestionProtocolTests
{
    [Fact]
    public void PiDialogRoundTripUsesTheSameIdAndRawOption()
    {
        const string line = """
            {"type":"extension_ui_request","id":"uuid-1","method":"select","title":"[Plan] Which approach?","options":["1. Alpha — fast","2. Beta — safe","3. Type something."]}
            """;
        var request = PiExtensionUi.Parse(line);
        Assert.NotNull(request);
        Assert.True(request!.ExpectsResponse);
        var registration = PiExtensionUi.ToRegistration("s1", request);
        Assert.Equal("Plan", registration.Questions[0].Header);
        Assert.Equal("Which approach?", registration.Questions[0].Question);
        Assert.True(registration.Questions[0].AllowFreeform);
        Assert.Contains(registration.Questions[0].Options, option => option.Label == "Alpha");

        var native = PiExtensionUi.ToNative(request, new AgentQuestionDelivery
        {
            Kind = AgentQuestionDeliveryKind.Answer,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Alpha"] }]
        });
        using var doc = JsonDocument.Parse(native.Json);
        Assert.Equal("extension_ui_response", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("uuid-1", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("1. Alpha — fast", doc.RootElement.GetProperty("value").GetString());
        Assert.Null(native.StashFreeform);
    }

    [Fact]
    public void PiFreeformSelectStashesTheFollowUpInput()
    {
        var request = PiExtensionUi.Parse("""
            {"type":"extension_ui_request","id":"uuid-9","method":"select","title":"Pick?","options":["1. Alpha — a","2. Type something."]}
            """)!;
        var native = PiExtensionUi.ToNative(request, new AgentQuestionDelivery
        {
            Kind = AgentQuestionDeliveryKind.Answer,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Text = "my words" }]
        });
        using var doc = JsonDocument.Parse(native.Json);
        Assert.Equal("2. Type something.", doc.RootElement.GetProperty("value").GetString());
        Assert.Equal("my words", native.StashFreeform);

        var followUp = PiExtensionUi.Parse("""
            {"type":"extension_ui_request","id":"uuid-10","method":"input","title":"Pick?\n\nType your answer:"}
            """)!;
        Assert.Equal("uuid-10", followUp.Id);
        Assert.Equal("""{"type":"extension_ui_response","id":"uuid-10","value":"my words"}""",
            PiExtensionUi.BuildResponse(followUp.Id, value: native.StashFreeform));
    }

    [Fact]
    public void PiMultiSelectBecomesCommaSeparatedIndexesAndCancelUsesCancelled()
    {
        var request = PiExtensionUi.Parse("""
            {"type":"extension_ui_request","id":"m1","method":"input","placeholder":"1,3","title":"[Scope] Which?\n\n1. Alpha — a\n2. Beta — b\n\nEnter the numbers of all that apply, comma-separated."}
            """)!;
        var registration = PiExtensionUi.ToRegistration("s1", request);
        Assert.True(registration.Questions[0].MultiSelect);
        Assert.True(registration.Questions[0].AllowEmpty);
        var native = PiExtensionUi.ToNative(request, new AgentQuestionDelivery
        {
            Kind = AgentQuestionDeliveryKind.Answer,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Beta", "Alpha"] }]
        });
        using var doc = JsonDocument.Parse(native.Json);
        Assert.Equal("2,1", doc.RootElement.GetProperty("value").GetString());

        var cancelled = PiExtensionUi.ToNative(request, new AgentQuestionDelivery { Kind = AgentQuestionDeliveryKind.Cancel });
        Assert.Contains("\"cancelled\":true", cancelled.Json);
        Assert.Contains("\"id\":\"m1\"", cancelled.Json);
    }

    [Fact]
    public void PiFireAndForgetDoesNotExpectAResponse()
    {
        var request = PiExtensionUi.Parse("""{"type":"extension_ui_request","id":"n1","method":"setWidget"}""");
        Assert.NotNull(request);
        Assert.False(request!.ExpectsResponse);
        Assert.Null(PiRpcSessionManager.ParseEventLine("""{"type":"extension_ui_request","id":"n1","method":"setWidget"}"""));
    }

    [Fact]
    public void CodexRequestPreservesIdsAndReturnsTheCurrentAnswersMap()
    {
        using var doc = JsonDocument.Parse("""
            {"id":17,"method":"item/tool/requestUserInput","params":{"threadId":"thr","turnId":"turn","itemId":"item","questions":[{"id":"q-secret","header":"Key","question":"Token?","isSecret":true,"isOther":true,"options":[{"label":"Skip","description":"no"}]}]}}
            """);
        var request = CodexUserInputProtocol.Parse(doc.RootElement)!;
        Assert.Equal(17, request.Id);
        Assert.Equal("thr", request.ThreadId);
        Assert.Equal("turn", request.TurnId);
        Assert.Equal("item", request.ItemId);
        var registration = CodexUserInputProtocol.ToRegistration("s1", request);
        Assert.Equal("17", registration.CorrelationId);
        Assert.True(registration.Questions[0].Secret);
        var json = CodexUserInputProtocol.BuildResult(request.Id, new Dictionary<string, string[]>
        {
            ["q-secret"] = ["stored-token"]
        });
        using var response = JsonDocument.Parse(json);
        Assert.Equal(17, response.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("stored-token", response.RootElement.GetProperty("result").GetProperty("answers")
            .GetProperty("q-secret").GetProperty("answers")[0].GetString());
        Assert.DoesNotContain("decision", json);
    }

    [Fact]
    public void CodexCancelIsAnErrorNotAnEmptyAnswer()
    {
        var json = CodexUserInputProtocol.BuildError(3, "User cancelled the question");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(3, doc.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(-32001, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("result", out _));
    }

    [Fact]
    public void ClaudeAskUserQuestionRoundTripKeepsPermissionsIndependent()
    {
        const string line = """
            {"type":"control_request","request_id":"req-7","request":{"subtype":"can_use_tool","tool_name":"AskUserQuestion","tool_use_id":"toolu_1","input":{"questions":[{"question":"Which library?","header":"Lib","multiSelect":false,"options":[{"label":"React","description":"ui"},{"label":"Vue","description":"other"}]}]}}}
            """;
        var request = ClaudeControlProtocol.Parse(line)!;
        Assert.True(ClaudeControlProtocol.IsAskUserQuestion(request));
        var registration = ClaudeControlProtocol.ToRegistration("s1", request);
        Assert.Equal("req-7", registration.CorrelationId);
        Assert.Equal("toolu_1", registration.ToolUseId);
        var json = ClaudeControlProtocol.BuildAskResponse(request, new AgentQuestionDelivery
        {
            Kind = AgentQuestionDeliveryKind.Answer,
            Answers = [new AgentQuestionAnswerData { QuestionId = "q0", Selected = ["Vue"] }]
        });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("control_response", doc.RootElement.GetProperty("type").GetString());
        var inner = doc.RootElement.GetProperty("response");
        Assert.Equal("success", inner.GetProperty("subtype").GetString());
        Assert.Equal("req-7", inner.GetProperty("request_id").GetString());
        var decision = inner.GetProperty("response");
        Assert.Equal("allow", decision.GetProperty("behavior").GetString());
        Assert.Equal("Vue", decision.GetProperty("updatedInput").GetProperty("answers").GetProperty("Which library?").GetString());
        Assert.Equal("React", decision.GetProperty("updatedInput").GetProperty("questions")[0].GetProperty("options")[0].GetProperty("label").GetString());
        Assert.False(decision.TryGetProperty("updatedPermissions", out _));

        var other = ClaudeControlProtocol.Parse("""
            {"type":"control_request","request_id":"bash-1","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"git status"}}}
            """)!;
        Assert.False(ClaudeControlProtocol.IsAskUserQuestion(other));
        Assert.True(ClaudeControlProtocol.IsPermissionRequest(other));
        using var allowed = JsonDocument.Parse(ClaudeControlProtocol.BuildAllowOriginal(other));
        Assert.Equal("git status", allowed.RootElement.GetProperty("response").GetProperty("response")
            .GetProperty("updatedInput").GetProperty("command").GetString());
        Assert.Equal(
            ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages", "--permission-mode", "bypassPermissions", "--permission-prompt-tool", "stdio"],
            ClaudeAgentSessionManager.BuildArguments(null, null, null));
        using var denied = JsonDocument.Parse(ClaudeControlProtocol.BuildDeny("req-7", "User skipped the question"));
        var deny = denied.RootElement.GetProperty("response");
        Assert.Equal("success", deny.GetProperty("subtype").GetString());
        Assert.Equal("req-7", deny.GetProperty("request_id").GetString());
        Assert.Equal("deny", deny.GetProperty("response").GetProperty("behavior").GetString());
        Assert.Equal("User skipped the question", deny.GetProperty("response").GetProperty("message").GetString());

        var plan = ClaudeControlProtocol.Parse("""
            {"type":"control_request","request_id":"plan-1","request":{"subtype":"can_use_tool","tool_name":"ExitPlanMode","input":{"plan":"1. Read"}}}
            """)!;
        Assert.False(ClaudeControlProtocol.IsAskUserQuestion(plan));
        using var allowedPlan = JsonDocument.Parse(ClaudeControlProtocol.BuildAllowOriginal(plan));
        Assert.Equal("1. Read", allowedPlan.RootElement.GetProperty("response").GetProperty("response")
            .GetProperty("updatedInput").GetProperty("plan").GetString());
    }
}
