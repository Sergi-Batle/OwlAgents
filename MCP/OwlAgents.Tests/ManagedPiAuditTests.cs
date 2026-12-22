using OwlAgents.Core.Audit;

namespace OwlAgents.Tests;

public sealed class ManagedPiAuditTests
{
    [Fact]
    public async Task ManagedTranscriptsLinkOwlAndNativeIdsAcrossAllQueries()
    {
        using var home = new AuditTestHome(fixtures: false);
        const string internalId = "b439e58959344d13b8ed553e2394ef72";
        var root = Path.Combine(home.Home, "managed-pi");
        var directory = Path.Combine(root, internalId);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "session.jsonl");
        File.WriteAllText(file, """
            {"type":"session","id":"pi-child","cwd":"C:/work","timestamp":"2026-10-09T08:00:00Z"}
            {"type":"message","timestamp":"2026-10-09T08:01:00Z","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed","content":[]}}
            {"type":"message","timestamp":"2026-10-09T08:02:00Z","message":{"role":"assistant","stopReason":"aborted","errorMessage":"WebSocket closed 1000","content":[]}}
            {"type":"message","timestamp":"2026-10-09T08:03:00Z","message":{"role":"assistant","stopReason":"stop","content":[{"type":"text","text":"done"}]}}
            """);
        home.Write("pi", "native.jsonl", """{"type":"session","id":"native-pi","cwd":"C:/work","timestamp":"2026-10-09T08:00:00Z"}""");
        var service = new AuditService(new AuditOptions(home.Home, root));
        var managed = Assert.Single((await service.SessionsAsync(new() { OwlManaged = true })).Sessions);
        Assert.Equal("pi-child", managed.NativeSessionId);
        Assert.Equal(internalId, managed.InternalSessionId);
        Assert.True(managed.OwlManaged);
        Assert.Null(managed.FailureCount); // Metadata discovery still avoids materializing events.
        Assert.Single((await service.SessionsAsync(new() { OwlManaged = false })).Sessions);
        Assert.Single((await service.SessionsAsync(new() { Session = internalId })).Sessions);
        Assert.Empty((await service.SessionsAsync(new() { InternalSessionId = "missing" })).Sessions);
        var errors = await service.SearchAsync(new() { InternalSessionId = internalId, FailuresOnly = true });
        Assert.Empty(errors.Events);
        errors = await service.SearchAsync(new() { InternalSessionId = internalId, FailuresOnly = true, IncludeRecovered = true });
        Assert.Equal(2, errors.TotalMatched);
        Assert.All(errors.Events, e => { Assert.True(e.OwlManaged); Assert.Equal(internalId, e.InternalSessionId); Assert.Equal(file, e.SourceFile); Assert.True(e.Recovered); });
        Assert.Single((await service.SearchAsync(new() { OwlManaged = true, FailuresOnly = true, IncludeRecovered = true, Text = "fetch failed" })).Events);
        var stats = await service.StatsAsync(new() { OwlManaged = true });
        Assert.Equal(0, stats.FailureCount);
        Assert.Equal(2, stats.RecoveredFailureCount);
        var detail = await service.SessionAsync(internalId);
        Assert.Equal(internalId, detail.Session.InternalSessionId);
        Assert.Equal(0, detail.Session.FailureCount);
        Assert.Equal(2, detail.Session.RecoveredFailureCount);
        Assert.Equal("recovered", detail.Session.Status);
    }

    [Fact]
    public void ManagedRootIsOptionalAndDoesNotInventAnOwlIdForArbitraryPaths()
    {
        using var home = new AuditTestHome(fixtures: false);
        Assert.DoesNotContain(new AuditOptions(home.Home).Sources, s => s.OwlManaged);
        var source = new AuditSource("pi", home.Home, OwlManaged: true);
        Assert.Null(source.InternalSessionId(Path.Combine(home.Home, "native", "s.jsonl")));
        Assert.Null(source.InternalSessionId(Path.Combine(home.Home, "s.jsonl")));
    }
}
