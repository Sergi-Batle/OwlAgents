using OwlAgents.Core.Audit;
using System.Security.Cryptography;

namespace OwlAgents.Tests;

public sealed class AuditServiceTests
{
    [Theory]
    [InlineData("claude", "claude-one", 4)]
    [InlineData("codex", "thread-one", 4)]
    [InlineData("pi", "pi-one", 3)]
    public async Task RealisticFixturesNormalizeProviderSessionAndCalls(string provider, string nativeId, int calls)
    {
        using var home = new AuditTestHome();
        var sessions = await home.Service.SessionsAsync(new() { Provider = provider });
        var session = Assert.Single(sessions.Sessions);
        Assert.Equal(nativeId, session.NativeSessionId);
        Assert.StartsWith(provider + ":" + nativeId + ":", session.Id);
        Assert.Null(session.EventCount); Assert.Null(session.ToolCallCount);
        Assert.Null(session.FailureCount); Assert.Null(session.SkillAttributionCount);
        Assert.NotNull(session.StartedAt);
        var detail = await home.Service.SessionAsync(session.Id);
        Assert.Equal(calls, detail.Session.ToolCallCount);
        Assert.Equal(1, detail.Session.FailureCount - (provider == "codex" ? 1 : 0));
        Assert.All(detail.Events, e => Assert.Equal(session.Id, e.SessionId));
        Assert.All(detail.Events, e => Assert.True(e.Line > 0));
        Assert.Contains(detail.ToolCalls, c => c.Status == "unknown");
        Assert.Contains(detail.ToolCalls, c => c.Status == "failed");
    }

    [Fact]
    public async Task SkillsHaveConfidenceBasisAndEvidenceAndCatalogsAreNotUse()
    {
        using var home = new AuditTestHome();
        var result = await home.Service.SearchAsync(new() { Limit = 1000 });
        var skills = result.Events.SelectMany(e => e.Skills).ToArray();
        Assert.Contains(skills, s => s.Skill == "demo:invoked" && s.Confidence == "exact" && s.Basis == "invocation");
        Assert.Contains(skills, s => s.Skill == "read-skill" && s.Confidence == "strong" && s.Basis == "read_request");
        Assert.Contains(skills, s => s.Skill == "shell-skill" && s.Confidence == "strong");
        Assert.Contains(skills, s => s.Skill == "structured-skill" && s.Confidence == "strong");
        Assert.Contains(skills, s => s.Skill == "nested-skill" && s.Confidence == "heuristic");
        Assert.Contains(skills, s => s.Skill == "requested-skill" && s.Confidence == "heuristic" && s.Basis == "mention");
        Assert.DoesNotContain(skills, s => s.Skill.StartsWith("catalog-"));
        Assert.All(skills, s => { Assert.True(s.Evidence.Line > 0); Assert.NotEmpty(s.Evidence.Reason); Assert.NotEmpty(s.Evidence.SourceFile); });
        var failedRead = Assert.Single(result.Events, e => e.Kind == "tool_call" && e.CallId == "pi-read");
        Assert.True(failedRead.IsFailure);
        Assert.All(failedRead.Skills, s => Assert.Equal("read_request", s.Basis));
    }

    [Fact]
    public async Task CodexMirrorsAreNotDoubleCountedAndOrphanResultHasUnknownStatus()
    {
        using var home = new AuditTestHome();
        var result = await home.Service.SessionAsync("thread-one");
        Assert.Equal("root-one", result.Session.RootSessionId);
        Assert.Equal("parent-one", result.Session.ParentSessionId);
        Assert.Equal(2, result.Events.Count(e => e.Kind == "message"));
        var orphan = Assert.Single(result.ToolCalls, c => c.CallId == "orphan");
        Assert.Null(orphan.Call);
        Assert.Equal("unknown", orphan.Status);
        Assert.Equal("succeeded", Assert.Single(result.ToolCalls, c => c.CallId == "shell-one").Status);
        Assert.Contains(result.Events, e => e.Tool == "functions.exec_command" && e.Kind == "tool_result");
        Assert.Contains(result.Events, e => e.Cwd == @"C:\work\demo\subdir");
    }

    [Fact]
    public async Task PiKeepsBothBranchesAndNumericMessageTime()
    {
        using var home = new AuditTestHome();
        var result = await home.Service.SessionAsync("pi-one");
        Assert.Equal(@"C:\synthetic\parent.jsonl", result.Session.ParentSessionId);
        Assert.Contains(result.Events, e => e.NativeId == "p3" && e.ParentId == "p2");
        Assert.Contains(result.Events, e => e.NativeId == "p5" && e.ParentId == "p4");
        Assert.NotNull(Assert.Single(result.Events, e => e.CallId == "pi-pending").Timestamp);
    }

    [Fact]
    public async Task InvalidTruncatedAndFutureRecordsDoNotLoseLaterRecords()
    {
        using var home = new AuditTestHome();
        var result = await home.Service.SearchAsync(new() { Provider = "claude" });
        Assert.Contains(result.Coverage.Diagnostics, d => d.Code == "invalid_json" && d.Line == 13);
        Assert.Contains(result.Coverage.Diagnostics, d => d.Code == "non_object_record" && d.Line == 12);
        Assert.Contains(result.Events, e => e.NativeType == "future_event" && e.Timestamp is null);
        home.Write("pi", "variations.jsonl", "{bad\nnull\n{\"type\":\"future\",\"message\":false,\"timestamp\":[]}\n{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"after corruption\"}}");
        var pi = await home.Service.SearchAsync(new() { Provider = "pi", Text = "after corruption" });
        Assert.Single(pi.Events);
        Assert.Contains(pi.Coverage.Diagnostics, d => d.Code == "missing_session_id");
    }

    [Fact]
    public async Task FiltersCombineLiteralTextPathsDatesAndSkillConfidence()
    {
        using var home = new AuditTestHome();
        var result = await home.Service.SearchAsync(new()
        {
            Provider = "CLAUDE", Session = "claude-one", Cwd = "WORK/demo", Tool = "read",
            Skill = "READ-SKILL", Confidence = "strong", Text = "SKILL.md",
            From = AuditFilter.ParseDate("2026-10-01T11:00:04+02:00"), To = AuditFilter.ParseDate("2026-10-01T09:00:04Z")
        });
        Assert.Single(result.Events);
        Assert.Equal("tool_call", result.Events[0].Kind);
        Assert.Empty((await home.Service.SearchAsync(new() { Text = "[.*]" })).Events);
        Assert.Empty((await home.Service.SearchAsync(new() { Provider = "pi", Confidence = "exact" })).Events);
        Assert.Empty((await home.Service.SearchAsync(new() { From = AuditFilter.ParseDate("2026-11-01T00:00:00Z") })).Events);
    }

    [Fact]
    public async Task TicketFilterUsesCompleteIdsAcrossSessionsSearchAndStats()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "tickets.jsonl", """
            {"type":"session","id":"tickets"}
            {"type":"message","message":{"role":"user","content":"TASK-909 and task-909, plus TASK-928"}}
            {"type":"message","message":{"role":"user","content":"TASK-9090 is another ticket"}}
            {"type":"message","message":{"role":"user","content":"prefixTASK-909 is not a ticket"}}
            """);
        var filter = new AuditFilter { Ticket = "task-909" };
        var search = await home.Service.SearchAsync(filter);
        Assert.Single(search.Events);
        Assert.Contains("TASK-909 and", search.Events[0].Text);
        Assert.Single((await home.Service.SessionsAsync(filter)).Sessions);
        var stats = await home.Service.StatsAsync(filter);
        Assert.Equal(1, stats.EventCount);
        Assert.Equal(2, stats.Tickets.Count);
        var ticket = Assert.Single(stats.Tickets, t => t.Ticket == "TASK-909");
        Assert.Equal("TASK-909", ticket.Ticket);
        Assert.Equal(1, ticket.EventCount);
        var all = await home.Service.StatsAsync();
        Assert.Contains(all.Tickets, t => t.Ticket == "TASK-928" && t.EventCount == 1);
        Assert.Contains(all.Tickets, t => t.Ticket == "TASK-9090" && t.EventCount == 1);
        await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SearchAsync(new() { Ticket = "TASK-909.*" }));
    }

    [Fact]
    public async Task SkillFilterAndStatsNormalizePrefixesCaseAndLeafButRetainEvidence()
    {
        using var home = new AuditTestHome(false);
        var variants = new[] { "demo-code", "/demo-code", "DEMO-Code", "skill:/DEMO-Code", "$demo-code" };
        var lines = new List<string> { "{\"type\":\"queue-operation\",\"sessionId\":\"variants\"}" };
        foreach (var (skill, index) in variants.Select((skill, index) => (skill, index)))
            lines.Add(System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "assistant", sessionId = "variants", message = new
                {
                    role = "assistant", content = new[] { new
                    {
                        type = "tool_use", id = $"skill-{index}", name = "Skill", input = new { skill }
                    } }
                }
            }));
        home.Write("claude", "variants.jsonl", string.Join("\n", lines));
        foreach (var name in new[] { "demo-code", "/DEMO-CODE", "skill:/demo-code", "$demo-code" })
        {
            var result = await home.Service.SearchAsync(new() { Skill = name, Confidence = "exact" });
            Assert.Equal(variants.Length, result.TotalMatched);
            Assert.Equal(variants, result.Events.SelectMany(e => e.Skills).Select(s => s.Skill).OrderBy(s => Array.IndexOf(variants, s)));
        }
        var stats = await home.Service.StatsAsync(new() { Skill = "skill:/DEMO-Code" });
        var aggregate = Assert.Single(stats.Skills);
        Assert.Equal("demo-code", aggregate.Skill);
        Assert.Equal(variants.Length, aggregate.Exact);
    }

    [Fact]
    public async Task FailedCallAndResultFilterTogetherButStatsCountFailureOnce()
    {
        using var home = new AuditTestHome();
        var filter = new AuditFilter { Provider = "claude", Tool = "Bash", FailuresOnly = true };
        var result = await home.Service.SearchAsync(filter);
        Assert.Equal(2, result.TotalMatched);
        Assert.All(result.Events, e => Assert.Equal("fail-call", e.CallId));
        var stats = await home.Service.StatsAsync(filter);
        Assert.Equal(1, stats.FailureCount);
        Assert.Equal(1, stats.ToolCallCount);
        Assert.Equal(1, stats.Tools["Bash"]);
    }

    [Fact]
    public async Task PagesHaveStableOrderTotalAndNextOffset()
    {
        using var home = new AuditTestHome();
        var first = await home.Service.SearchAsync(new() { Limit = 3 });
        var second = await home.Service.SearchAsync(new() { Limit = 3, Offset = 3 });
        Assert.Equal(first.TotalMatched, second.TotalMatched);
        Assert.Equal(3, first.NextOffset);
        Assert.Empty(first.Events.Select(e => e.Id).Intersect(second.Events.Select(e => e.Id)));
        Assert.True(first.Events[0].Timestamp >= second.Events[0].Timestamp);
        var beyond = await home.Service.SearchAsync(new() { Offset = 1000 });
        Assert.Empty(beyond.Events); Assert.Null(beyond.NextOffset);
        var sessions = await home.Service.SessionsAsync(new() { Limit = 1 });
        Assert.Equal(3, sessions.TotalMatched); Assert.Equal("pi", sessions.Sessions[0].Provider);
        var detail = await home.Service.SessionAsync("pi-one", 2, 2);
        Assert.Equal(2, detail.Count); Assert.Equal(4, detail.NextOffset);
        Assert.All(detail.Events, e => Assert.InRange(e.Line, 3, 4));
    }

    [Fact]
    public async Task StatsCountAllMatchesAndSeparateSkillEvidence()
    {
        using var home = new AuditTestHome();
        var stats = await home.Service.StatsAsync(new() { Limit = 1 });
        Assert.Equal(3, stats.SessionCount);
        Assert.Equal(11, stats.ToolCallCount);
        Assert.Equal(4, stats.FailureCount);
        Assert.Equal(3, stats.Providers.Count);
        Assert.Contains(stats.Skills, s => s.Skill == "demo:invoked" && s.Exact == 1 && s.Strong == 0);
        var filtered = await home.Service.StatsAsync(new() { Skill = "pi-skill", Confidence = "strong" });
        Assert.Equal(1, filtered.SkillAttributionCount);
        Assert.Single(filtered.Skills); Assert.Equal(1, filtered.FailureCount);
    }

    [Fact]
    public async Task NativeIdCollisionsDoNotMergeSubagentsOrArchivedCopies()
    {
        using var home = new AuditTestHome();
        home.Write("claude", "subagents/agent-test.jsonl", "{\"type\":\"user\",\"sessionId\":\"claude-one\",\"message\":{\"role\":\"user\",\"content\":\"subagent\"}}");
        var sessions = await home.Service.SessionsAsync(new() { Session = "claude-one" });
        Assert.Equal(2, sessions.TotalMatched);
        Assert.Equal(2, sessions.Sessions.Select(s => s.Id).Distinct().Count());
        var error = await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SessionAsync("claude-one"));
        Assert.Contains("ambiguous", error.Message);
        foreach (var session in sessions.Sessions)
            Assert.Equal(1, (await home.Service.SessionAsync(session.Id)).Coverage.ScannedFiles);
        home.Write("codex", "copy.jsonl", "{\"type\":\"session_meta\",\"payload\":{\"id\":\"thread-one\"}}", archived: true);
        var codex = await home.Service.SessionsAsync(new() { Provider = "codex", Session = "thread-one" });
        Assert.Equal(2, codex.TotalMatched); Assert.Contains(codex.Sessions, s => s.Archived);
    }

    [Fact]
    public async Task SearchUsesFullTextButReturnedTextIsBoundedAndFilesNeverChange()
    {
        using var home = new AuditTestHome(false);
        var file = home.Write("pi", "long.jsonl", "{\"type\":\"session\",\"id\":\"long\"}\n" +
            System.Text.Json.JsonSerializer.Serialize(new { type = "message", message = new { role = "user", content = new string('x', 20000) + "tail-marker" } }));
        var before = SHA256.HashData(File.ReadAllBytes(file));
        var result = await home.Service.SearchAsync(new() { Text = "tail-marker" });
        var e = Assert.Single(result.Events);
        Assert.True(e.TextTruncated); Assert.Equal(AuditService.MaximumTextLength, e.Text.Length);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(file)));
    }

    [Fact]
    public async Task DiagnosticsAreBoundedAndMissingRootsOrLockedFilesDoNotAbort()
    {
        using var home = new AuditTestHome(false);
        var file = home.Write("claude", "broken.jsonl", string.Join("\n", Enumerable.Repeat("{broken", 150)));
        var r = await home.Service.SearchAsync();
        Assert.Equal(150, r.Coverage.DiagnosticCount); Assert.Equal(100, r.Coverage.Diagnostics.Count);
        using var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        r = await home.Service.SearchAsync();
        Assert.Contains(r.Coverage.Diagnostics, d => d.Code == "file_unreadable");
        var missing = await new AuditService(new AuditOptions(Path.Combine(home.Home, "absent"))).SessionsAsync();
        Assert.Empty(missing.Sessions); Assert.Equal(4, missing.Coverage.DiagnosticCount);
    }

    [Fact]
    public async Task CancellationAndInvalidFiltersPropagateBeforeReading()
    {
        using var home = new AuditTestHome();
        await Assert.ThrowsAsync<OperationCanceledException>(() => home.Service.SearchAsync(cancellationToken: new(true)));
        await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SearchAsync(new() { Limit = 0 }));
        await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SearchAsync(new() { Provider = "grok" }));
        await Assert.ThrowsAsync<ArgumentException>(() => home.Service.SearchAsync(new() { Confidence = "certain" }));
    }

    [Fact]
    public async Task CodeModeTextBlockEnvelopesExposeExitStatusAndReadBodiesCannotOverrideSuccess()
    {
        using var home = new AuditTestHome(false);
        home.Write("codex", "envelopes.jsonl", """
            {"type":"session_meta","payload":{"id":"envelopes"}}
            {"type":"response_item","payload":{"type":"custom_tool_call_output","call_id":"fail","output":[{"type":"text","text":"{\"exit_code\":3,\"output\":\"synthetic\"}"}]}}
            {"type":"response_item","payload":{"type":"function_call_output","call_id":"ok","output":{"isError":false,"text":"Exit code: 9\nA code sample in a successfully read document"}}}
            """);
        var result = await home.Service.SessionAsync("envelopes");
        Assert.True(Assert.Single(result.Events, e => e.CallId == "fail").IsFailure);
        Assert.False(Assert.Single(result.Events, e => e.CallId == "ok").IsFailure);
        Assert.Equal(1, result.Session.FailureCount);
    }

    [Fact]
    public async Task SessionsNeverUsesEventParserAndItsMetadataMatchesFullDetail()
    {
        using var home = new AuditTestHome();
        var lightweight = new AuditService(home.Options)
        {
            EventReader = (_, _, _, _) => throw new InvalidOperationException("Full event parser must not run for discovery.")
        };
        var sessions = await lightweight.SessionsAsync(new() { Limit = 1 });
        Assert.Equal(3, sessions.TotalMatched);
        Assert.Equal(3, sessions.Coverage.ScannedFiles);
        foreach (var session in (await lightweight.SessionsAsync()).Sessions)
        {
            var full = (await home.Service.SessionAsync(session.Id)).Session;
            Assert.Equal(full with { EventCount = null, ToolCallCount = null, FailureCount = null, RecoveredFailureCount = null, Status = null, SkillAttributionCount = null }, session);
        }
        // A future turn_context can change cwd; discovery matches the changed value too.
        Assert.Single((await lightweight.SessionsAsync(new() { Cwd = "subdir" })).Sessions);
        Assert.Single((await lightweight.SessionsAsync(new() { From = AuditFilter.ParseDate("2026-10-03T00:00:00Z") })).Sessions);
    }

    [Fact]
    public async Task SearchAndStatsRejectFilesByMetadataBeforeMaterializingEvents()
    {
        using var home = new AuditTestHome();
        var parsed = new List<string>();
        var service = new AuditService(home.Options)
        {
            EventReader = (source, file, diagnostics, cancellation) =>
            {
                parsed.Add(source.Provider);
                return AuditParser.ReadAsync(source, file, diagnostics, cancellation);
            }
        };
        var search = await service.SearchAsync(new() { Cwd = "subdir" });
        Assert.NotEmpty(search.Events); Assert.Equal(new[] { "codex" }, parsed);
        parsed.Clear();
        var stats = await service.StatsAsync(new() { Session = "pi-one" });
        Assert.Equal(1, stats.SessionCount); Assert.Equal(new[] { "pi" }, parsed);
        parsed.Clear();
        var sessions = await service.SessionsAsync(new() { Tool = "read", Cwd = "other" });
        Assert.Single(sessions.Sessions); Assert.Empty(parsed); // Reuses the Pi artifact parsed by stats.
        Assert.NotNull(sessions.Sessions[0].ToolCallCount);
    }

    [Fact]
    public async Task MetadataDiscoveryKeepsOutOfOrderTimesAndMalformedLineCoverage()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "unordered.jsonl", """
            {"type":"session","id":"unordered","timestamp":"2026-10-04T00:00:00Z","cwd":"C:\\work"}
            {broken
            {"type":"message","timestamp":"2026-10-01T00:00:00Z","message":{"role":"assistant","model":"early","content":"synthetic"}}
            {"type":"message","timestamp":"2026-10-03T00:00:00Z","message":{"role":"assistant","model":"latest-reported","content":"synthetic"}}
            """);
        var sessions = await home.Service.SessionsAsync(new() { Limit = 1 });
        var session = Assert.Single(sessions.Sessions);
        Assert.Equal(AuditFilter.ParseDate("2026-10-01T00:00:00Z"), session.StartedAt);
        Assert.Equal(AuditFilter.ParseDate("2026-10-04T00:00:00Z"), session.LastEventAt);
        Assert.Equal("latest-reported", session.Model);
        Assert.Equal(3, session.RecordCount);
        Assert.Equal(1, sessions.Coverage.DiagnosticCount);
        Assert.Equal(2, Assert.Single(sessions.Coverage.Diagnostics).Line);
    }
}
