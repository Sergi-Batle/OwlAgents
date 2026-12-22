using OwlAgents.Core.Audit;

namespace OwlAgents.Tests;

public sealed class AuditRecoveryTests
{
    [Fact]
    public async Task LaterAssistantRecoversProviderErrorButNotFinalErrorOrToolFailure()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "recovery.jsonl", """
            {"type":"session","id":"recovery"}
            {"type":"message","id":"err","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed","content":[]}}
            {"type":"message","id":"ok","parentId":"err","message":{"role":"assistant","stopReason":"stop","content":[{"type":"text","text":"recovered"}]}}
            {"type":"message","id":"tool","parentId":"ok","message":{"role":"toolResult","toolCallId":"failed-tool","toolName":"read","isError":true,"content":"missing"}}
            {"type":"message","id":"last","parentId":"tool","message":{"role":"assistant","stopReason":"error","errorMessage":"final error","content":[]}}
            """);
        var detail = await home.Service.SessionAsync("recovery");
        var recovered = Assert.Single(detail.Events, e => e.Recovered);
        Assert.True(recovered.IsFailure);
        Assert.Equal(3, recovered.RecoveredBySeq);
        Assert.Equal("heuristic", recovered.RecoveryConfidence);
        Assert.Equal("later_assistant_without_error", recovered.RecoveryEvidence!.Reason);
        Assert.Equal(2, detail.Session.FailureCount);
        Assert.Equal(1, detail.Session.RecoveredFailureCount);
        Assert.Equal("failed", detail.Session.Status);
        var filter = new AuditFilter { FailuresOnly = true };
        Assert.Equal(2, (await home.Service.SearchAsync(filter)).TotalMatched);
        Assert.Equal(3, (await home.Service.SearchAsync(filter with { IncludeRecovered = true })).TotalMatched);
        var stats = await home.Service.StatsAsync(filter with { IncludeRecovered = true });
        Assert.Equal(2, stats.FailureCount);
        Assert.Equal(1, stats.RecoveredFailureCount);
    }

    [Theory]
    [InlineData("pi", true)]
    [InlineData("pi", false)]
    [InlineData("codex", true)]
    [InlineData("codex", false)]
    public async Task RetryEndRequiresExplicitSuccess(string provider, bool success)
    {
        using var home = new AuditTestHome(false);
        var session = provider == "pi" ? """{"type":"session","id":"retry"}""" : """{"type":"session_meta","payload":{"id":"retry"}}""";
        var error = provider == "pi" ? """{"type":"message","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed"}}""" :
            """{"type":"event_msg","payload":{"type":"error","message":"provider unavailable"}}""";
        var retry = provider == "pi" ? $"{{\"type\":\"auto_retry_end\",\"success\":{success.ToString().ToLowerInvariant()}}}" :
            $"{{\"type\":\"event_msg\",\"payload\":{{\"type\":\"retry_end\",\"success\":{success.ToString().ToLowerInvariant()}}}}}";
        home.Write(provider, "retry.jsonl", session + "\n" + error + "\n" + retry);
        var detail = await home.Service.SessionAsync("retry");
        var failed = Assert.Single(detail.Events, e => e.IsFailure == true);
        Assert.Equal(success, failed.Recovered);
        Assert.Equal(success ? "strong" : null, failed.RecoveryConfidence);
        Assert.Equal(success ? 0 : 1, detail.Session.FailureCount);
        Assert.Equal(success ? 1 : 0, detail.Session.RecoveredFailureCount);
        Assert.Equal(success ? "recovered" : "failed", detail.Session.Status);
        Assert.Equal(success ? 0 : 1, (await home.Service.SessionsAsync(new() { FailuresOnly = true })).TotalMatched);
    }

    [Fact]
    public async Task CodexLaterAssistantIsHeuristicRecoveryButRetryStartAloneIsNot()
    {
        using var home = new AuditTestHome(false);
        home.Write("codex", "assistant.jsonl", """
            {"type":"session_meta","payload":{"id":"assistant"}}
            {"type":"event_msg","payload":{"type":"error","message":"provider unavailable"}}
            {"type":"event_msg","payload":{"type":"retry_start"}}
            {"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}}
            {"type":"event_msg","payload":{"type":"error","message":"final provider error"}}
            {"type":"event_msg","payload":{"type":"retry_start"}}
            """);
        var detail = await home.Service.SessionAsync("assistant");
        var recovered = Assert.Single(detail.Events, e => e.Recovered);
        Assert.Equal("heuristic", recovered.RecoveryConfidence);
        Assert.Equal(4, recovered.RecoveredBySeq);
        Assert.Equal(1, detail.Session.FailureCount);
        Assert.Equal(1, detail.Session.RecoveredFailureCount);
    }

    [Fact]
    public async Task OtherPiBranchAndAnotherErrorAreNotRecovery()
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "branches.jsonl", """
            {"type":"session","id":"branches"}
            {"type":"message","id":"root","message":{"role":"user","content":"go"}}
            {"type":"message","id":"err","parentId":"root","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed"}}
            {"type":"message","id":"other","parentId":"root","message":{"role":"assistant","stopReason":"stop","content":"another branch"}}
            {"type":"message","id":"err2","parentId":"err","message":{"role":"assistant","stopReason":"aborted","content":"partial"}}
            """);
        var detail = await home.Service.SessionAsync("branches");
        Assert.Equal(2, detail.Session.FailureCount);
        Assert.Equal(0, detail.Session.RecoveredFailureCount);
        Assert.DoesNotContain(detail.Events, e => e.Recovered);
    }
}
