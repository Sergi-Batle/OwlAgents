using OwlAgents.Core.Audit;

namespace OwlAgents.Tests;

public sealed class AuditCacheTests
{
    [Fact]
    public async Task PagesReuseParsedFilesAndPreserveDiagnostics()
    {
        using var home = new AuditTestHome();
        var parses = 0;
        var service = new AuditService(home.Options)
        {
            EventReader = (source, file, report, ct) =>
            { Interlocked.Increment(ref parses); return AuditParser.ReadAsync(source, file, report, ct); }
        };
        var first = await service.SearchAsync(new() { Provider = "claude", Limit = 2 });
        var second = await service.SearchAsync(new() { Provider = "claude", Limit = 2, Offset = 2 });
        Assert.Equal(1, parses);
        Assert.Equal(first.TotalMatched, second.TotalMatched);
        Assert.Equal(first.Coverage.Diagnostics, second.Coverage.Diagnostics);
        Assert.InRange(service.CachedBytes, 1, home.Options.MaxCacheBytes);
    }

    [Fact]
    public async Task AppendedAndTruncatedFilesInvalidateTheCache()
    {
        using var home = new AuditTestHome(false);
        var path = home.Write("pi", "one.jsonl", "{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"one\"}}\n");
        var before = await home.Service.SearchAsync(new() { Provider = "pi" });
        File.AppendAllText(path, "{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"two\"}}\n");
        var appended = await home.Service.SearchAsync(new() { Provider = "pi" });
        Assert.Equal(before.TotalMatched + 1, appended.TotalMatched);
        File.WriteAllText(path, "{\"type\":\"message\",\"message\":{\"role\":\"user\",\"content\":\"replacement\"}}\n");
        var replaced = await home.Service.SearchAsync(new() { Provider = "pi" });
        Assert.Single(replaced.Events);
        Assert.Contains("replacement", replaced.Events[0].Text);
    }

    [Fact]
    public async Task OversizedArtifactsAreNotKeptAndResultsRemainComplete()
    {
        using var home = new AuditTestHome();
        var options = new AuditOptions(home.Home) { MaxCacheBytes = 1 };
        var service = new AuditService(options);
        var result = await service.SearchAsync(new() { Provider = "codex" });
        Assert.NotEmpty(result.Events);
        Assert.Equal(0, service.CachedBytes);
    }
}
