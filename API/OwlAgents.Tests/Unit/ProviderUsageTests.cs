using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Claude;
using OwlAgents.Core.Services.Codex;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class ProviderUsageTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Pi_CumulativeCountersAndCompactedContextRemainSeparate()
    {
        var data = ProviderUsageParser.Pi(Json("""
            {"tokens":{"input":50000,"output":10000,"cacheRead":40000,"cacheWrite":5000,"total":105000},
             "cost":0.45,"contextUsage":{"tokens":null,"contextWindow":200000,"percent":null}}
            """), "s1", "rpc-1");
        Assert.Equal("snapshot", data.CounterKind);
        Assert.Equal(105000, data.TotalTokens);
        Assert.Equal(0.45m, data.CostUsd);
        Assert.Equal(200000, data.ContextWindowTokens);
        Assert.Null(data.ContextUsedTokens);
        Assert.Null(data.ContextPercent);
        Assert.Null(ProviderUsageParser.Pi(Json("{}"), "s1").InputTokens);
    }

    [Fact]
    public async Task Pi_RpcResponseIsCapturedOnceAndOnlyForAnOwnedRequest()
    {
        var captured = new List<SessionUsageChangedEvent>();
        var manager = new PiRpcSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<PiRpcSessionManager>.Instance)
        {
            UsagePublisher = (data, _) => { captured.Add(data); return Task.CompletedTask; }
        };
        var session = new PiRpcSessionManager.PiSession("s1", "dir", @"C:\repo");
        var evt = PiRpcSessionManager.ParseEventLine("""
            {"type":"response","command":"get_session_stats","id":"rpc-1","success":true,
             "data":{"tokens":{"input":100},"contextUsage":null}}
            """);
        await manager.HandleEventAsync(session, evt);
        Assert.Empty(captured);
        session.UsageRequests.Add("rpc-1");
        await manager.HandleEventAsync(session, evt);
        await manager.HandleEventAsync(session, evt);
        Assert.Equal(100, Assert.Single(captured).InputTokens);
        Assert.Empty(session.UsageRequests);
    }

    [Theory]
    [InlineData("agent_end")]
    [InlineData("auto_compaction_end")]
    [InlineData("agent_settled")]
    public async Task Pi_RefreshesAfterRelevantEventsWithoutCompletingAgentEnd(string type)
    {
        var requests = 0;
        var manager = new PiRpcSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<PiRpcSessionManager>.Instance)
        {
            UsageRequester = _ => { requests++; return Task.CompletedTask; },
            StatusPublisher = (_, _, _) => Task.CompletedTask
        };
        var session = new PiRpcSessionManager.PiSession("s1", "dir", @"C:\repo");
        session.BeginTurn();
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine($"{{\"type\":\"{type}\"}}"));
        Assert.Equal(1, requests);
        Assert.Equal(type != "agent_settled", session.TurnActive);
    }

    [Fact]
    public async Task Pi_PersistsFinalUsageBeforePublishingIdle_WithoutBlockingTheReader()
    {
        var events = new List<string>();
        var manager = new PiRpcSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<PiRpcSessionManager>.Instance)
        {
            UsageRequester = s => { s.UsageRequests.Add("final-stats"); return Task.CompletedTask; },
            UsagePublisher = (_, _) => { events.Add("usage"); return Task.CompletedTask; },
            StatusPublisher = (_, status, _) => { events.Add(status); return Task.CompletedTask; }
        };
        var session = new PiRpcSessionManager.PiSession("s1", "dir", @"C:\repo");
        session.BeginTurn();
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine("""{"type":"agent_settled"}"""));
        Assert.Empty(events);
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine("""
            {"type":"response","command":"get_session_stats","id":"final-stats","success":true,"data":{"tokens":{"total":100}}}
            """));
        Assert.Equal(["usage", "Idle"], events);
    }

    [Fact]
    public async Task Pi_UnsupportedStatsReleaseSettlement_AndDoNotFailTheTurn()
    {
        var statuses = new List<string>();
        var manager = new PiRpcSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<PiRpcSessionManager>.Instance)
        {
            UsageRequester = s => { s.UsageRequests.Add("unsupported"); return Task.CompletedTask; },
            StatusPublisher = (_, status, _) => { statuses.Add(status); return Task.CompletedTask; }
        };
        var session = new PiRpcSessionManager.PiSession("s1", "dir", @"C:\repo");
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine("""{"type":"agent_settled"}"""));
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine("""
            {"type":"response","command":"get_session_stats","id":"unsupported","success":false,"error":"unknown command"}
            """));
        Assert.Equal(["Idle"], statuses);
        Assert.Empty(session.UsageRequests);
    }

    [Fact]
    public async Task Pi_LateStatsNeverSettleANewerTurn()
    {
        var statuses = new List<string>();
        var manager = new PiRpcSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<PiRpcSessionManager>.Instance)
        {
            UsageRequester = s => { s.UsageRequests.Add("old-final"); return Task.CompletedTask; },
            UsagePublisher = (_, _) => Task.CompletedTask,
            StatusPublisher = (_, status, _) => { statuses.Add(status); return Task.CompletedTask; }
        };
        var session = new PiRpcSessionManager.PiSession("s1", "dir", @"C:\repo");
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine("""{"type":"agent_settled"}"""));
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine("""{"type":"agent_start"}"""));
        await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine("""
            {"type":"response","command":"get_session_stats","id":"old-final","success":true,"data":{}}
            """));
        Assert.Equal(["Running"], statuses);
        Assert.True(session.TurnActive);
    }

    [Fact]
    public async Task Codex_ActualNotificationUsesLastForContextAndTotalForBilling()
    {
        SessionUsageChangedEvent? captured = null;
        var manager = new CodexAppServerSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<CodexAppServerSessionManager>.Instance)
        {
            UsagePublisher = (usage, _) => { captured = usage; return Task.CompletedTask; }
        };
        var threads = (ConcurrentDictionary<string, string>)typeof(CodexAppServerSessionManager)
            .GetField("_threadSessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        threads["thread-1"] = "s1";
        var message = Json("""
            {"params":{"threadId":"thread-1","turnId":"turn-2","tokenUsage":{
             "total":{"inputTokens":800000,"outputTokens":10000,"cachedInputTokens":600000,"totalTokens":810000},
             "last":{"inputTokens":40000,"outputTokens":2000,"totalTokens":42000},"modelContextWindow":200000}}}
            """);
        await manager.HandleNotificationAsync("thread/tokenUsage/updated", message);
        Assert.NotNull(captured);
        Assert.Equal("s1", captured.InternalSessionId);
        Assert.Equal("snapshot", captured.CounterKind);
        Assert.Equal(810000, captured.TotalTokens);
        Assert.Equal(42000, captured.ContextUsedTokens);
        Assert.Equal(600000, captured.CacheReadTokens);
        Assert.Null(captured.CostUsd);
        Assert.Equal(captured.EventId, ProviderUsageParser.Codex(message.GetProperty("params"), "s1").EventId);
        await manager.HandleNotificationAsync("item/completed", Json("""
            {"params":{"threadId":"thread-1","turnId":"turn-2","item":{"type":"contextCompaction","id":"c1"}}}
            """));
        Assert.Equal("context", captured.CounterKind);
        Assert.Null(captured.InputTokens);
        Assert.Null(captured.ContextUsedTokens);
        captured = null;
        threads.Clear();
        await manager.HandleNotificationAsync("thread/tokenUsage/updated", message);
        Assert.Null(captured);
    }

    [Fact]
    public async Task Codex_QuotaBindsOnlyToSessionsObservedInThisRuntime()
    {
        var bindings = new List<string>();
        var manager = new CodexAppServerSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<CodexAppServerSessionManager>.Instance)
        {
            UsagePublisher = (_, _) => Task.CompletedTask,
            LimitsPublisher = (sessions, _, _) => { bindings.AddRange(sessions); return Task.CompletedTask; }
        };
        var threads = (ConcurrentDictionary<string, string>)typeof(CodexAppServerSessionManager)
            .GetField("_threadSessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        threads["old"] = "old-session";
        threads["current"] = "current-session";
        await manager.HandleNotificationAsync("account/rateLimits/updated", Json("""
            {"params":{"rateLimits":{"primary":{"usedPercent":80}}}}
            """));
        Assert.Empty(bindings);
        await manager.HandleNotificationAsync("thread/tokenUsage/updated", Json("""
            {"params":{"threadId":"current","turnId":"t1","tokenUsage":{"total":{"totalTokens":100},"last":{"totalTokens":50}}}}
            """));
        Assert.Equal(["current-session"], bindings);
        bindings.Clear();
        await manager.HandleNotificationAsync("account/rateLimits/updated", Json("""
            {"params":{"rateLimits":{"primary":{"usedPercent":85}}}}
            """));
        Assert.Equal(["current-session"], bindings);
        typeof(CodexAppServerSessionManager).GetMethod("StopProcess", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, null);
        bindings.Clear();
        await manager.HandleNotificationAsync("account/rateLimits/updated", Json("""
            {"params":{"rateLimits":{"primary":{"usedPercent":90}}}}
            """));
        Assert.Empty(bindings);
    }

    [Fact]
    public void Claude_StatuslineContextUsesInputOnlyAndDoesNotInventMissingFields()
    {
        var context = ProviderUsageParser.ClaudeContext(Json("""
            {"context_window":{"context_window_size":200000,"used_percentage":30,
             "current_usage":{"input_tokens":10000,"output_tokens":2000,
             "cache_creation_input_tokens":5000,"cache_read_input_tokens":45000}}}
            """));
        Assert.Equal(60000, context.Used);
        Assert.Equal(200000, context.Window);
        Assert.Equal(30, context.Percent);
        Assert.Null(ProviderUsageParser.ClaudeContext(Json("""{"context_window":{"current_usage":null}}""")).Used);
        var evt = ClaudeAgentSessionManager.ParseEventLine("""
            {"type":"result","uuid":"result-1","usage":{"input_tokens":500000,"output_tokens":null},"total_cost_usd":0.5}
            """);
        Assert.NotNull(evt!.Usage);
        Assert.Null(evt.Usage.ContextUsedTokens);
        Assert.Null(evt.Usage.ContextWindowTokens);
        Assert.Null(evt.Usage.OutputTokens);
        Assert.Equal("result-1", evt.MessageId);
    }

    [Fact]
    public void Claude_NativeAssistantContextAndWholeTreeSnapshots_DoNotUseHistoricalTokensAsContext()
    {
        var assistant = ClaudeAgentSessionManager.ParseEventLine("""
            {"type":"assistant","parent_tool_use_id":null,"message":{"id":"m1","model":"claude-real",
             "usage":{"input_tokens":10000,"output_tokens":2000,"cache_read_input_tokens":45000,"cache_creation_input_tokens":5000},"content":[]}}
            """)!;
        var result = ClaudeAgentSessionManager.ParseEventLine("""
            {"type":"result","uuid":"r1","total_cost_usd":1.5,"usage":{"input_tokens":1},
             "modelUsage":{"claude-real":{"inputTokens":100000,"outputTokens":10000,"cacheReadInputTokens":40000,
                "cacheCreationInputTokens":5000,"contextWindow":200000},
              "subagent-model":{"inputTokens":20000,"outputTokens":2000,"cacheReadInputTokens":1000,
                "cacheCreationInputTokens":0,"contextWindow":100000}}}
            """)!;
        var captured = ClaudeAgentSessionManager.CreateUsageEvent("s1", "r1", result.Usage!, assistant.Context);
        Assert.Equal("snapshot", captured.CounterKind);
        Assert.Equal("snapshot", captured.CostCounterKind);
        Assert.Equal(120000, captured.InputTokens);
        Assert.Equal(60000, captured.ContextUsedTokens);
        Assert.Equal(200000, captured.ContextWindowTokens);
        Assert.Equal("provider-reported/whole-tree", captured.Purpose);
        var subagent = ClaudeAgentSessionManager.ParseEventLine("""
            {"type":"assistant","parent_tool_use_id":"sub1","message":{"usage":{"input_tokens":90000},"content":[]}}
            """)!;
        Assert.Null(subagent.Context);
        Assert.Equal(ClaudeEventKind.ContextCleared, ClaudeAgentSessionManager.ParseEventLine(
            """{"type":"system","subtype":"compact_boundary","uuid":"c1"}""")!.Kind);
    }

    [Fact]
    public void Claude_CrashZeroDoesNotReplaceKnownCumulativeCost()
    {
        var result = ClaudeAgentSessionManager.ParseEventLine("""
            {"type":"result","subtype":"error_during_execution","stop_reason":null,"total_cost_usd":0,
             "usage":{"input_tokens":null},"modelUsage":{"model":{"inputTokens":0,"outputTokens":0}}}
            """)!;
        Assert.Null(result.Usage!.CostUsd);
        Assert.Null(result.Usage.InputTokens);
    }

    [Fact]
    public void Codex_QuotaSupportsMultipleBucketsAndUnknownAccount()
    {
        var limits = ProviderUsageParser.CodexLimits(Json("""
            {"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":81,"windowDurationMins":300,"resetsAt":2000000000}},
             "other":{"secondary":{"usedPercent":96,"windowDurationMins":10080,"resetsAt":2000000010}}}}
            """), "runtime-scope");
        Assert.Equal("available", limits.Status);
        Assert.Null(limits.AccountId);
        Assert.Equal(2, limits.Windows!.Count);
        Assert.Equal("critical", AgentCapacityPolicy.QuotaPressure(limits));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(2000000000).UtcDateTime, limits.Windows[0].ResetsAt);
        Assert.Null(ProviderUsageParser.CodexLimits(Json("{}"), "scope").Windows);
        limits.Windows[0].ResetsAt = DateTime.UtcNow.AddSeconds(-1);
        Assert.Equal("stale", limits.Freshness);
        Assert.Equal("unknown", AgentCapacityPolicy.QuotaPressure(limits));
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData(69.9, "normal")]
    [InlineData(70.0, "watch")]
    [InlineData(85.0, "high")]
    [InlineData(95.0, "critical")]
    public void ContextThresholdsAreAdviceOnly(double? percent, string pressure)
        => Assert.Equal(pressure, AgentCapacityPolicy.ContextPressure(percent is { } p ? (decimal)p : null));

    [Fact]
    public void FreshnessDoesNotTurnOldOrLegacyContextIntoCurrentCapacity()
    {
        var usage = new SessionUsageData { ContextPercent = 99 };
        Assert.Equal("unknown", usage.Freshness);
        usage.ObservedAt = DateTime.UtcNow.AddMinutes(-6);
        Assert.Equal("stale", usage.Freshness);
        Assert.Equal("refresh-usage", AgentCapacityPolicy.Advice(usage));
        Assert.DoesNotContain("IsReplay", JsonSerializer.Serialize(usage));
    }
}
