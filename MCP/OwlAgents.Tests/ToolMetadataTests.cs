using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OwlAgents.Core.Models;
using OwlAgents.Mcp.Infrastructure;
using OwlAgents.Mcp.Mcp;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using OwlAgents.Core.Audit;

namespace OwlAgents.Tests;

public sealed class ToolMetadataTests
{
    [Fact]
    public void ToolsExposeExpectedStructuredSafetyAnnotations()
    {
        var attributes = typeof(OwlTools).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>())
            .Where(attribute => attribute is not null)
            .Cast<McpServerToolAttribute>()
            .ToDictionary(attribute => attribute.Name!);

        Assert.Equal(43, attributes.Count);

        // Una tool nueva que no entre en OwlToolOrder saldria en el sitio que quisiera el diccionario
        // del SDK, asi que la lista de orden tiene que cubrir exactamente las tools declaradas.
        Assert.Equal(
            attributes.Keys.OrderBy(name => name, StringComparer.Ordinal),
            OwlToolOrder.Names.OrderBy(name => name, StringComparer.Ordinal));
        Assert.All(attributes.Values, attribute =>
        {
            Assert.True(attribute.UseStructuredContent);
            Assert.NotNull(attribute.OutputSchemaType);
        });

        Assert.Equal(typeof(AgentProvidersResult), attributes["owl_agent_providers"].OutputSchemaType);
        Assert.Equal(typeof(AgentMachinesResult), attributes["owl_agent_machines"].OutputSchemaType);
        Assert.Equal(typeof(AgentWorkspacesResult), attributes["owl_agent_workspaces"].OutputSchemaType);
        Assert.Equal(typeof(AgentModelsResult), attributes["owl_agent_models"].OutputSchemaType);
        Assert.Equal(typeof(AgentListResult), attributes["owl_agent_list"].OutputSchemaType);
        Assert.Equal(typeof(AgentSessionConfigListResult),
            attributes["owl_agent_session_configs"].OutputSchemaType);
        Assert.Equal(typeof(AgentPromptListResult), attributes["owl_agent_prompts"].OutputSchemaType);
        Assert.Equal(typeof(AgentPromptSaveResult), attributes["owl_agent_prompt_create"].OutputSchemaType);
        Assert.Equal(typeof(AgentPromptSaveResult), attributes["owl_agent_prompt_update"].OutputSchemaType);
        Assert.Equal(typeof(AgentSessionListResult), attributes["owl_agent_sessions"].OutputSchemaType);
        Assert.Equal(typeof(AgentStartResult), attributes["owl_agent_start"].OutputSchemaType);
        Assert.Equal(typeof(AgentPoolStartResult), attributes["owl_agent_pool_start"].OutputSchemaType);
        Assert.Equal(typeof(AgentTurnResult), attributes["owl_agent_send"].OutputSchemaType);
        Assert.Equal(typeof(AgentTurnResult), attributes["owl_agent_resume"].OutputSchemaType);
        Assert.Equal(typeof(AgentOutputResult), attributes["owl_agent_output"].OutputSchemaType);
        Assert.Equal(typeof(AgentOutputResult), attributes["owl_agent_wait"].OutputSchemaType);
        Assert.Equal(typeof(AgentPoolWaitResult), attributes["owl_agent_pool_wait_any"].OutputSchemaType);
        Assert.Equal(typeof(AgentStopResult), attributes["owl_agent_stop"].OutputSchemaType);
        Assert.Equal(typeof(AgentModelChangeResult), attributes["owl_agent_model"].OutputSchemaType);
        Assert.Equal(typeof(AgentUsageResult), attributes["owl_agent_usage"].OutputSchemaType);
        Assert.Equal(typeof(ProviderQuotaResult), attributes["owl_provider_quota"].OutputSchemaType);
        Assert.Equal(typeof(GetProviderLimitsRs), attributes["owl_agent_provider_limits"].OutputSchemaType);
        Assert.Equal(typeof(GetAgentCapacityRs), attributes["owl_agent_capacity"].OutputSchemaType);
        Assert.Equal(typeof(AgentFileChangesResult),
            attributes["owl_agent_file_changes"].OutputSchemaType);
        Assert.Equal(typeof(AgentQuestionsResult), attributes["owl_agent_questions"].OutputSchemaType);
        Assert.Equal(typeof(AgentQuestionAnswerResult), attributes["owl_agent_answer"].OutputSchemaType);
        Assert.Equal(typeof(AgentQuestionAnswerResult), attributes["owl_agent_question_cancel"].OutputSchemaType);
        Assert.Equal(typeof(McpProfileListResult), attributes["owl_mcp_profiles"].OutputSchemaType);
        Assert.Equal(typeof(McpProfileStatusResult), attributes["owl_mcp_profile_status"].OutputSchemaType);
        Assert.Equal(typeof(McpProfileApplyResult), attributes["owl_mcp_profile_apply"].OutputSchemaType);

        var agentReadOnly = new[]
        {
            "owl_agent_providers", "owl_agent_machines", "owl_agent_workspaces", "owl_agent_models",
            "owl_agent_list", "owl_agent_session_configs", "owl_agent_prompts", "owl_agent_sessions",
            "owl_agent_groups", "owl_agent_group_context",
            "owl_agent_output",
            "owl_agent_wait", "owl_agent_pool_wait_any",
            "owl_agent_usage", "owl_provider_quota", "owl_agent_file_changes", "owl_agent_questions"
        };
        foreach (var name in agentReadOnly)
        {
            var tool = attributes[name];
            Assert.True(tool.ReadOnly);
            Assert.False(tool.Destructive);
            Assert.True(tool.Idempotent);
            Assert.True(tool.OpenWorld);
        }

        var wait = typeof(OwlTools).GetMethod(nameof(OwlTools.WaitForAgentTurn))!;
        Assert.Equal(7200, wait.GetParameters().Single(parameter => parameter.Name == "waitSeconds").DefaultValue);
        Assert.Equal(true, wait.GetParameters().Single(parameter => parameter.Name == "requireProgress").DefaultValue);
        var waitAny = typeof(OwlTools).GetMethod(nameof(OwlTools.WaitForAnyAgentPoolMember))!;
        Assert.Equal(7200, waitAny.GetParameters().Single(parameter => parameter.Name == "waitSeconds").DefaultValue);

        var start = attributes["owl_agent_start"];
        Assert.False(start.ReadOnly);
        Assert.False(start.Destructive);
        Assert.True(start.Idempotent);
        Assert.True(start.OpenWorld);

        var poolStart = attributes["owl_agent_pool_start"];
        Assert.False(poolStart.ReadOnly);
        Assert.False(poolStart.Destructive);
        Assert.True(poolStart.Idempotent);
        Assert.True(poolStart.OpenWorld);

        var send = attributes["owl_agent_send"];
        Assert.False(send.ReadOnly);
        Assert.False(send.Destructive);
        Assert.False(send.Idempotent);
        Assert.True(send.OpenWorld);

        var resume = attributes["owl_agent_resume"];
        Assert.False(resume.ReadOnly);
        Assert.False(resume.Destructive);
        Assert.False(resume.Idempotent);
        Assert.True(resume.OpenWorld);
        var stop = attributes["owl_agent_stop"];
        Assert.False(stop.ReadOnly);
        Assert.True(stop.Destructive);
        Assert.True(stop.Idempotent);
        Assert.True(stop.OpenWorld);

        // Un alta crea fila nueva cada vez; una edicion por id se puede repetir sin cambiar el
        // resultado. Ninguna de las dos borra nada.
        var promptCreate = attributes["owl_agent_prompt_create"];
        Assert.False(promptCreate.ReadOnly);
        Assert.False(promptCreate.Destructive);
        Assert.False(promptCreate.Idempotent);
        Assert.True(promptCreate.OpenWorld);

        var promptUpdate = attributes["owl_agent_prompt_update"];
        Assert.False(promptUpdate.ReadOnly);
        Assert.False(promptUpdate.Destructive);
        Assert.True(promptUpdate.Idempotent);
        Assert.True(promptUpdate.OpenWorld);

        var model = attributes["owl_agent_model"];
        Assert.False(model.ReadOnly);
        Assert.False(model.Destructive);
        Assert.True(model.Idempotent);
        Assert.True(model.OpenWorld);

        // Las tools de perfiles no salen de esta maquina: leen el catalogo y escriben ficheros de
        // configuracion, asi que OpenWorld va en false y no entran en el lote de agente.
        foreach (var name in new[] { "owl_mcp_profiles", "owl_mcp_profile_status",
            "owl_audit_sessions", "owl_audit_session", "owl_audit_search", "owl_audit_stats",
            "owl_agent_provider_limits", "owl_agent_capacity" })
        {
            var profileTool = attributes[name];
            Assert.True(profileTool.ReadOnly);
            Assert.False(profileTool.Destructive);
            Assert.True(profileTool.Idempotent);
            Assert.False(profileTool.OpenWorld);
        }

        var apply = attributes["owl_mcp_profile_apply"];
        Assert.False(apply.ReadOnly);
        Assert.False(apply.Destructive);
        Assert.True(apply.Idempotent);
        Assert.False(apply.OpenWorld);
    }

    [Fact]
    public void SerializedToolResultsContainEveryRequiredOutputSchemaProperty()
    {
        var options = OwlAgents.Mcp.Program.ToolJsonOptions;
        var tools = typeof(OwlTools)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Select(method => (method, attribute: method.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(pair => pair.attribute is not null)
            .ToArray();

        Assert.Equal(43, tools.Length);
        Assert.All(tools, pair =>
        {
            Assert.NotNull(pair.attribute!.OutputSchemaType);
            Assert.Equal(typeof(CallToolResult), UnwrapTask(pair.method.ReturnType));
        });

        var schemaTypes = tools
            .Select(pair => pair.attribute!.OutputSchemaType!)
            .Distinct()
            .ToArray();

        Assert.Equal(
            Representatives.Keys.OrderBy(type => type.Name),
            schemaTypes.OrderBy(type => type.Name));

        foreach (var type in schemaTypes)
        {
            var schema = options.GetJsonSchemaAsNode(type);
            Assert.NotNull(schema);

            foreach (var sample in Representatives[type])
            {
                var json = JsonSerializer.SerializeToNode(sample, type, options);
                Assert.NotNull(json);
                AssertRequiredPropertiesPresent(schema, json, schema, type.Name);
            }
        }
    }

    [Fact]
    public void ToolJsonOptions_WriteDatabaseDatesWithExplicitUtcOffset()
    {
        var unspecifiedUtc = DateTime.SpecifyKind(new DateTime(2026, 9, 2, 22, 0, 0), DateTimeKind.Unspecified);
        var payload = new AgentSessionListResult(
            [Session(AgentSessionStatus.Idle) with { CreatedAt = unspecifiedUtc }], 1, true, "machine-1");

        var json = JsonSerializer.SerializeToElement(payload, OwlAgents.Mcp.Program.StructuredOutputJsonOptions);
        var createdAt = json.GetProperty("sessions")[0].GetProperty("createdAt").GetString();

        Assert.Equal("2026-09-02T22:00:00Z", createdAt);
        Assert.True(DateTimeOffset.TryParse(createdAt, out _));
    }

    [Theory]
    [InlineData(nameof(OwlTools.GetAgentSessions))]
    [InlineData(nameof(OwlTools.StartAgent))]
    [InlineData(nameof(OwlTools.SendAgentMessage))]
    [InlineData(nameof(OwlTools.ResumeAgent))]
    [InlineData(nameof(OwlTools.GetAgentOutput))]
    [InlineData(nameof(OwlTools.WaitForAgentTurn))]
    public void SessionToolDescriptionsExplainUtcTimestamps(string methodName)
    {
        var description = typeof(OwlTools).GetMethod(methodName)!
            .GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;
        Assert.Contains("UTC (Z)", description);
        Assert.Contains("time zone", description);
    }

    [Fact]
    public void OutputSummaryExplainsUtcWithoutChangingTimestampValues()
    {
        var result = OwlToolResults.Create(new AgentOutputResult("session-1",
            Session(AgentSessionStatus.Idle), [Message("Done")], 2));
        Assert.Contains("UTC (Z)", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        var ts = result.StructuredContent!.Value.GetProperty("messages")[0].GetProperty("ts").GetString();
        Assert.EndsWith("Z", ts);
    }

    private static Type UnwrapTask(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>)
            ? type.GetGenericArguments()[0]
            : type;

    internal static void AssertRequiredPropertiesPresent(
        JsonNode schema,
        JsonNode instance,
        JsonNode rootSchema,
        string path)
    {
        schema = ResolveRef(schema, rootSchema);

        if (instance is JsonValue)
        {
            return;
        }

        if (instance is JsonArray array)
        {
            var items = schema["items"];
            if (items is null)
            {
                return;
            }

            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is { } item)
                {
                    AssertRequiredPropertiesPresent(items, item, rootSchema, $"{path}[{index}]");
                }
            }

            return;
        }

        if (instance is not JsonObject obj)
        {
            return;
        }

        if (schema["required"] is JsonArray required)
        {
            foreach (var nameNode in required)
            {
                var name = nameNode?.GetValue<string>();
                Assert.False(string.IsNullOrEmpty(name), $"{path}: empty required property name.");
                Assert.True(
                    obj.ContainsKey(name!),
                    $"{path}: required property '{name}' is missing from serialized JSON.");
            }
        }

        if (schema["properties"] is not JsonObject properties)
        {
            return;
        }

        foreach (var property in properties)
        {
            if (property.Value is not null && obj.TryGetPropertyValue(property.Key, out var value) && value is not null)
            {
                AssertRequiredPropertiesPresent(property.Value, value, rootSchema, $"{path}.{property.Key}");
            }
        }
    }

    private static JsonNode ResolveRef(JsonNode schema, JsonNode rootSchema)
    {
        var reference = schema["$ref"]?.GetValue<string>();
        if (string.IsNullOrEmpty(reference) || !reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return schema;
        }

        JsonNode? current = rootSchema;
        foreach (var segment in reference[2..].Split('/'))
        {
            current = current is JsonObject obj ? obj[segment] : null;
            if (current is null)
            {
                throw new InvalidOperationException($"Unable to resolve schema $ref '{reference}'.");
            }
        }

        return current;
    }

    private static readonly Dictionary<Type, object[]> Representatives = new()
    {
        [typeof(GetProviderLimitsRs)] = [new GetProviderLimitsRs([new ProviderLimitsData("codex")])],
        [typeof(GetAgentCapacityRs)] = [new GetAgentCapacityRs([new AgentCapacityWorkspace(
            Sessions: [new AgentSessionCapacity(Usage: new SessionUsageData())])])],
        [typeof(AuditSessionsResult)] = [new AuditSessionsResult([], 0, 0, 0, null, new(0, 0, []))],
        [typeof(AuditSearchResult)] = [new AuditSearchResult([], 0, 0, 0, null, new(0, 0, []))],
        [typeof(AuditSessionResult)] = [new AuditSessionResult(
            new() { Id = "pi:synthetic:123", Provider = "pi", SourceFile = "synthetic.jsonl" },
            [], [], [], 0, 0, 0, null, new(0, 0, []))],
        [typeof(AuditStatsResult)] = [new AuditStatsResult(0, 0, 0, 0, 0,
            new Dictionary<string, long>(), new Dictionary<string, long>(), [], [], new(0, 0, []))],
        [typeof(McpProfileListResult)] =
        [
            new McpProfileListResult(@"C:ault\mcp_profiles\profiles.yaml", [], [], 0),
            new McpProfileListResult(
                @"C:ault\mcp_profiles\profiles.yaml",
                [
                    new McpProfileSummary(
                        "owl-actual", "owl", @"C:ault", "Estado de hoy.",
                        [new McpProfileClientPlan("claude", ["demo-sql"], 1)])
                ],
                ["demo-sql"],
                1)
        ],
        [typeof(McpProfileStatusResult)] =
        [
            new McpProfileStatusResult(
                "owl-actual", "owl", @"C:ault", @"C:ault\mcp_profiles\profiles.yaml", true, [], 0),
            new McpProfileStatusResult(
                "owl-minimo", "owl", @"C:ault", @"C:ault\mcp_profiles\profiles.yaml", false,
                [new McpProfileFileChange("codex", @"C:ault\.codex\config.toml", "pending", "3 lineas nuevas, 1 que se va")],
                1)
        ],
        [typeof(McpProfileApplyResult)] =
        [
            new McpProfileApplyResult(
                "owl-actual", "owl", @"C:ault", @"C:ault\mcp_profiles\profiles.yaml", false,
                ["claude"], [], 0, 0),
            new McpProfileApplyResult(
                "owl-minimo", "owl", @"C:ault", @"C:ault\mcp_profiles\profiles.yaml", true,
                ["claude", "codex"],
                [new McpProfileFileChange("claude+pi", @"C:ault\.mcp.json", "pending", "update: 2 lineas nuevas, 0 que se van")],
                0, 0)
        ],
        [typeof(AgentGroupResult)] =
        [
            new AgentGroupResult(),
            new AgentGroupResult(new AgentsGroupData(1, "owner", "team"), true)
        ],
        [typeof(AgentGroupListResult)] =
        [
            new AgentGroupListResult([], 0),
            new AgentGroupListResult([new AgentsGroupData(1, "owner", "team")], 1, 1)
        ],
        [typeof(GetAgentGroupContextRs)] =
        [
            new GetAgentGroupContextRs(),
            new GetAgentGroupContextRs(
                Group: new AgentsGroupData(1, "owner", "team"),
                Self: new AgentGroupMemberData("session-1", Provider: "claude"),
                Roster: [new AgentGroupMemberData("session-1", Provider: "claude")],
                RosterTotal: 1)
        ],
        [typeof(AgentMembershipResult)] =
        [
            new AgentMembershipResult(),
            new AgentMembershipResult(Session(AgentSessionStatus.Idle))
        ],
        [typeof(AgentProvidersResult)] =
        [
            new AgentProvidersResult([], 0),
            new AgentProvidersResult([Provider("claude")], 1, "Use a supported thinking level.")
        ],
        [typeof(AgentMachinesResult)] =
        [
            new AgentMachinesResult([], 0),
            new AgentMachinesResult(
                [new MachineData("machine-1", "owner", "Agent host", true, true, DateTime.UnixEpoch)], 1)
        ],
        [typeof(AgentWorkspacesResult)] =
        [
            new AgentWorkspacesResult([], 0),
            new AgentWorkspacesResult(
                [new AgentWorkspaceData("workspace-1", "Repo", @"C:\repos", "claude,codex", 2, true, DateTime.UnixEpoch)], 1)
        ],
        [typeof(AgentModelsResult)] =
        [
            new AgentModelsResult("claude", [], 0),
            new AgentModelsResult(
                "claude", [new LlmTypeData(1, 2, "Claude", "claude", "claude-sonnet", "low,high")], 1)
        ],
        [typeof(AgentSessionConfigListResult)] =
        [
            new AgentSessionConfigListResult([], 0),
            new AgentSessionConfigListResult(
                [
                    new AgentSessionConfigInfo(
                        1, "Plan de ticket", 2, "demo-plan", 7, "demo_plan", "Plan", true),
                    new AgentSessionConfigInfo(2, "Suelto", 3, "demo-code")
                ],
                2,
                true)
        ],
        [typeof(AgentPromptListResult)] =
        [
            new AgentPromptListResult([], 0),
            new AgentPromptListResult(
                [
                    new AgentPromptInfo(7, "demo_plan", "# Plan", 512, new DateTime(2026, 9, 20)),
                    new AgentPromptInfo(
                        8, "demo_code", "# Code", 6, new DateTime(2026, 9, 20), "# Code")
                ],
                2,
                true)
        ],
        [typeof(AgentPromptSaveResult)] =
        [
            new AgentPromptSaveResult(
                new AgentPromptInfo(9, "demo_test", "# Test", 6, new DateTime(2026, 9, 20), "# Test"),
                true)
        ],
        [typeof(AgentListResult)] =
        [
            new AgentListResult([], 0),
            new AgentListResult(
                [
                    new AgentConfigInfo(
                        2, "demo-translations", 13, "GitHub / claude-sonnet-4.6", "pi",
                        ["low", "high"], [new AgentConfigPrompt(2, 7, "demo_translate_web")],
                        "github-copilot/claude-sonnet-4.6"),
                    new AgentConfigInfo(3, "sin catalogo", 99, "", "", [], [])
                ],
                2,
                true)
        ],
        [typeof(AgentSessionListResult)] =
        [
            new AgentSessionListResult([], 0),
            new AgentSessionListResult([Session(AgentSessionStatus.Idle)], 1, true, "machine-1")
        ],
        [typeof(AgentStartResult)] =
        [
            new AgentStartResult(Session(AgentSessionStatus.Queued), "workspace:workspace-1", [], 0),
            new AgentStartResult(
                Session(AgentSessionStatus.Idle), @"C:\repos", [Message("Done")], 2, true, false)
        ],
        [typeof(AgentPoolStartResult)] =
        [
            new AgentPoolStartResult("pool-1", [], 0, 0, 0),
            new AgentPoolStartResult(
                "pool-1",
                [
                    new AgentPoolStartedMember(
                        "research", new AgentStartResult(Session(AgentSessionStatus.Queued), @"C:\\repo", [], 0),
                        new AgentPoolCursor("research", "session-1", 0)),
                    new AgentPoolStartedMember("review", Error: "provider unavailable")
                ],
                2, 1, 1)
        ],
        [typeof(AgentTurnResult)] =
        [
            new AgentTurnResult("session-1", Session(AgentSessionStatus.Unknown), [], 0),
            new AgentTurnResult("session-1", Session(AgentSessionStatus.Idle), [Message("Done")], 2, true, false)
        ],
        [typeof(AgentOutputResult)] =
        [
            new AgentOutputResult("session-1", Session(AgentSessionStatus.Unknown), [], 0),
            new AgentOutputResult(
                "session-1", Session(AgentSessionStatus.Idle), [Message("Done")], 2,
                new SessionUsageData(1, "session-1", "turn-1", "turn", 10, 20, 3, 4, 30, 100, 30, 0.01m, "reply", DateTime.UnixEpoch),
                true, false)
        ],
        [typeof(AgentPoolWaitResult)] =
        [
            new AgentPoolWaitResult("pool-1", [], [new AgentPoolCursor("review", "session-2", 0)], 0, 1, true),
            new AgentPoolWaitResult(
                "pool-1",
                [new AgentPoolReadyMember(
                    "research", "session-1",
                    new AgentOutputResult("session-1", Session(AgentSessionStatus.Idle), [Message("Done")], 2, Waited: true))],
                [new AgentPoolCursor("review", "session-2", 0)],
                1, 1)
        ],
        [typeof(RegisterAgentWaitResult)] =
        [
            new RegisterAgentWaitResult(),
            new RegisterAgentWaitResult(
                new AgentWaitData(WaitId: "w", Members: [new AgentWaitMemberData(MemberId: "s", InternalSessionId: "s", AnchorSeq: 2)]), true)
        ],
        [typeof(AgentWaitResult)] =
        [
            new AgentWaitResult(),
            new AgentWaitResult(
                new AgentWaitData(WaitId: "w", Members: [new AgentWaitMemberData(MemberId: "s", InternalSessionId: "s")]),
                [new AgentWaitEventData(EventId: 1, Type: "completed")], 1)
        ],
        [typeof(CancelAgentWaitResult)] =
        [
            new CancelAgentWaitResult(),
            new CancelAgentWaitResult(new AgentWaitData(WaitId: "w"), true)
        ],
        [typeof(AgentStopResult)] =
        [
            new AgentStopResult("session-1", Session(AgentSessionStatus.Unknown)),
            new AgentStopResult("session-1", Session(AgentSessionStatus.Stopped))
        ],
        [typeof(AgentModelChangeResult)] =
        [
            new AgentModelChangeResult(Session(AgentSessionStatus.Idle)),
            new AgentModelChangeResult(Session(AgentSessionStatus.Idle) with { LlmTypeID = 1, Thinking = "high" })
        ],
        [typeof(AgentUsageResult)] =
        [
            new AgentUsageResult("session-1", new SessionUsageData(), [], 0),
            new AgentUsageResult(
                "session-1",
                new SessionUsageData(2, "session-1", "turn-2", "turn", 10, 20, 3, 4, 30, 100, 30, 0.01m, "reply", DateTime.UnixEpoch),
                [new SessionUsageData(1, "session-1", "turn-1", "turn", 1, 2, 0, 0, 3, 100, 3, 0.001m, "reply", DateTime.UnixEpoch)],
                2)
        ],
        [typeof(ProviderQuotaResult)] =
        [
            new ProviderQuotaResult { Provider = "grok", Status = "unavailable", ObservedAt = DateTimeOffset.UtcNow },
            new ProviderQuotaResult { Provider = "grok", Status = "ok", Window = "weekly", UsedPercent = 23, RemainingPercent = 77,
                PeriodStart = DateTimeOffset.UtcNow.AddDays(-1), ResetsAt = DateTimeOffset.UtcNow.AddDays(6),
                ProductUsage = [new ProviderQuotaProduct("Build", 5)], ObservedAt = DateTimeOffset.UtcNow }
        ],
        [typeof(AgentFileChangesResult)] =
        [
            new AgentFileChangesResult("session-1", [], 0, 0),
            new AgentFileChangesResult(
                "session-1", [new SessionFileChangeData(3, "OwlAgents.Mcp/Mcp/OwlTools.cs", "update", "diff", DateTime.UnixEpoch)], 1, 3)
        ],
        [typeof(AgentQuestionsResult)] =
        [
            new AgentQuestionsResult("session-1", [], 0, false),
            new AgentQuestionsResult("session-1", [new AgentQuestionData { QuestionRequestId = "q1", State = "pending", Provider = "pi" }], 1, true)
        ],
        [typeof(AgentQuestionAnswerResult)] =
        [
            new AgentQuestionAnswerResult("session-1", "q1", "answered", true, true),
            new AgentQuestionAnswerResult("session-1", "q1", "provider_lost", false, false, "provider_lost", "callback lost")
        ]
    };

    private static AgentProviderInfo Provider(string provider) =>
        new(provider, provider, 1, [provider], true, true, true, true, false, false, false, true, ["low", "high"], "note");

    private static AgentSessionData Session(AgentSessionStatus status) =>
        new("session-1", "machine-1", "owner", "key", "external-1", "claude", @"C:\repos", @"C:\worktrees\session-1", "prompt", status,
            "reason", 2, DateTime.UnixEpoch, DateTime.UnixEpoch, null, 7, 1, 2, "high", "ticket", "TASK-1", "metadata", "Title", "workspace-1");

    private static AgentMessage Message(string text) =>
        new("agent", 1, 2, DateTime.UnixEpoch, text, "message-1", "Title", "Detail", true);
}
