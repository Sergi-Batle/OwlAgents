using OwlAgents.Core.Audit;

namespace OwlAgents.Tests;

public sealed class AuditRecoveryTurnTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NewPiUserTurnDoesNotRecoverEarlierFailure(bool linked, bool retry)
    {
        using var home = new AuditTestHome(false);
        var error = linked
            ? """{"type":"message","id":"error","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed"}}"""
            : """{"type":"message","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed"}}""";
        var user = linked
            ? """{"type":"message","id":"prompt","parentId":"error","message":{"role":"user","content":"new prompt"}}"""
            : """{"type":"message","message":{"role":"user","content":"new prompt"}}""";
        home.Write("pi", "turns.jsonl", Session("pi") + "\n" + error + "\n" + user + "\n" + PiSuccess(retry, linked ? "prompt" : null));
        await AssertUnrecovered(home.Service);
    }

    [Theory]
    [InlineData("user", false)]
    [InlineData("user", true)]
    [InlineData("user_message", false)]
    [InlineData("user_message", true)]
    [InlineData("turn_context", false)]
    [InlineData("turn_context", true)]
    [InlineData("task_started", false)]
    [InlineData("task_started", true)]
    public async Task CodexTurnBoundariesCutAssistantAndRetryRecoveryOnlyWhenAfterTheError(string marker, bool retry)
    {
        using var home = new AuditTestHome(false);
        var boundary = marker switch
        {
            "user" => """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"new prompt"}]}}""",
            "user_message" => """{"type":"event_msg","payload":{"type":"user_message","message":"new prompt"}}""",
            "turn_context" => """{"type":"turn_context","payload":{"turn_id":"new-turn","cwd":"C:/synthetic"}}""",
            _ => """{"type":"event_msg","payload":{"type":"task_started","turn_id":"new-turn"}}"""
        };
        var error = """{"type":"event_msg","payload":{"type":"error","message":"provider unavailable"}}""";
        var success = CodexSuccess(retry);
        home.Write("codex", "turns.jsonl", Session("codex") + "\n" + error + "\n" + boundary + "\n" + success);
        await AssertUnrecovered(home.Service);

        // A marker before the error establishes its turn; it must not prevent recovery within it.
        home.Write("codex", "turns.jsonl", Session("codex") + "\n" + boundary + "\n" + error + "\n" + success);
        var detail = await home.Service.SessionAsync("turns");
        var recovered = Assert.Single(detail.Events, e => e.IsFailure == true);
        Assert.True(recovered.Recovered);
        Assert.Equal(retry ? "strong" : "heuristic", recovered.RecoveryConfidence);
        Assert.Equal(4, recovered.RecoveredBySeq);
        Assert.Equal(0, detail.Session.FailureCount);
        Assert.Equal(1, detail.Session.RecoveredFailureCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PiUserOnAnotherBranchDoesNotCutSameTurnRecovery(bool retry)
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "turns.jsonl", Session("pi") + "\n" + """
            {"type":"message","id":"root","message":{"role":"user","content":"initial prompt"}}
            {"type":"message","id":"error","parentId":"root","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed"}}
            {"type":"message","id":"other-prompt","parentId":"root","message":{"role":"user","content":"prompt on another branch"}}
            """ + "\n" + PiSuccess(retry, "error"));
        var detail = await home.Service.SessionAsync("turns");
        var recovered = Assert.Single(detail.Events, e => e.IsFailure == true);
        Assert.True(recovered.Recovered);
        Assert.Equal(retry ? "strong" : "heuristic", recovered.RecoveryConfidence);
        Assert.Equal(5, recovered.RecoveredBySeq);
        Assert.Equal(0, detail.Session.FailureCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnlinkedPiUserCannotBeAssumedToBelongToAnotherBranch(bool retry)
    {
        using var home = new AuditTestHome(false);
        home.Write("pi", "turns.jsonl", Session("pi") + "\n" + """
            {"type":"message","id":"error","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed"}}
            {"type":"message","message":{"role":"user","content":[]}}
            """ + "\n" + PiSuccess(retry, "error"));
        await AssertUnrecovered(home.Service);
    }

    [Theory]
    [InlineData("pi")]
    [InlineData("codex")]
    public async Task RecoveryInNewTurnAppliesOnlyToThatTurnsFailure(string provider)
    {
        using var home = new AuditTestHome(false);
        var records = provider == "pi" ? """
            {"type":"message","id":"old-error","message":{"role":"assistant","stopReason":"error","errorMessage":"old failure"}}
            {"type":"message","id":"prompt","parentId":"old-error","message":{"role":"user","content":"new turn"}}
            {"type":"message","id":"new-error","parentId":"prompt","message":{"role":"assistant","stopReason":"error","errorMessage":"new failure"}}
            """ + "\n" + PiSuccess(true, "new-error") : """
            {"type":"event_msg","payload":{"type":"error","message":"old failure"}}
            {"type":"event_msg","payload":{"type":"task_started","turn_id":"new-turn"}}
            {"type":"event_msg","payload":{"type":"error","message":"new failure"}}
            """ + "\n" + CodexSuccess(true);
        home.Write(provider, "turns.jsonl", Session(provider) + "\n" + records);
        var detail = await home.Service.SessionAsync("turns");
        Assert.False(Assert.Single(detail.Events, e => e.Text == "old failure").Recovered);
        var recovered = Assert.Single(detail.Events, e => e.Text == "new failure");
        Assert.True(recovered.Recovered);
        Assert.Equal("strong", recovered.RecoveryConfidence);
        Assert.Equal(1, detail.Session.FailureCount);
        Assert.Equal(1, detail.Session.RecoveredFailureCount);
        Assert.Equal("failed", detail.Session.Status);
    }

    private static string Session(string provider) => provider == "pi"
        ? """{"type":"session","id":"turns"}""" : """{"type":"session_meta","payload":{"id":"turns"}}""";

    private static string PiSuccess(bool retry, string? parent)
    {
        var linkage = parent is null ? "" : $"\"id\":\"success\",\"parentId\":\"{parent}\",";
        return retry ? "{" + linkage + "\"type\":\"auto_retry_end\",\"success\":true}" :
            "{" + linkage + "\"type\":\"message\",\"message\":{\"role\":\"assistant\",\"stopReason\":\"stop\",\"content\":\"done\"}}";
    }

    private static string CodexSuccess(bool retry) => retry
        ? """{"type":"event_msg","payload":{"type":"retry_end","success":true}}"""
        : """{"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}}""";

    private static async Task AssertUnrecovered(AuditService service)
    {
        var detail = await service.SessionAsync("turns");
        var error = Assert.Single(detail.Events, e => e.IsFailure == true);
        Assert.False(error.Recovered);
        Assert.Null(error.RecoveredBySeq);
        Assert.Null(error.RecoveryEvidence);
        Assert.Null(error.RecoveryConfidence);
        Assert.Equal("failed", detail.Session.Status);
        Assert.Equal(1, detail.Session.FailureCount);
        Assert.Equal(0, detail.Session.RecoveredFailureCount);
        Assert.Single((await service.SearchAsync(new() { FailuresOnly = true })).Events);
        Assert.Single((await service.SearchAsync(new() { FailuresOnly = true, IncludeRecovered = true })).Events);
        var stats = await service.StatsAsync();
        Assert.Equal(1, stats.FailureCount);
        Assert.Equal(0, stats.RecoveredFailureCount);
    }
}
