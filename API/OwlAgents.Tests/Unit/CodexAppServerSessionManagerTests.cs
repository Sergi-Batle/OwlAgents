using System.Text.Json;
using System.Reflection;
using OwlAgents.Core.Services.Codex;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class CodexAppServerSessionManagerTests
{
    [Fact]
    public void InstalledExeResolverFindsTheNewestVersionWithoutAnUpdatedPath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"owl-codex-resolver-{Guid.NewGuid():N}");
        try
        {
            var bin = Path.Combine(root, "OpenAI", "Codex", "bin");
            var old = Path.Combine(bin, "old-version", "codex.exe");
            var current = Path.Combine(bin, "current-version", "codex.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            Directory.CreateDirectory(Path.GetDirectoryName(current)!);
            Directory.CreateDirectory(Path.Combine(bin, "incomplete-version"));
            File.WriteAllText(old, "fixture");
            File.WriteAllText(current, "fixture");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));
            File.SetLastWriteTimeUtc(current, DateTime.UtcNow);
            Assert.Equal(current, CodexAppServerSessionManager.FindInstalledExe(root));
        }
        finally { DeleteResolverFixture(root); }
    }

    [Theory]
    [InlineData("Programs")]
    [InlineData("")]
    public void InstalledExeResolverKeepsStableInstallationPaths(string prefix)
    {
        var root = Path.Combine(Path.GetTempPath(), $"owl-codex-resolver-{Guid.NewGuid():N}");
        try
        {
            var executable = Path.Combine(root, prefix, "OpenAI", "Codex", "bin", "codex.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllText(executable, "fixture");
            Assert.Equal(executable, CodexAppServerSessionManager.FindInstalledExe(root));
        }
        finally { DeleteResolverFixture(root); }
    }

    [Fact]
    public void InstalledExeResolverReturnsNullWhenNothingIsInstalled()
        => Assert.Null(CodexAppServerSessionManager.FindInstalledExe(
            Path.Combine(Path.GetTempPath(), $"owl-codex-resolver-{Guid.NewGuid():N}")));

    private static void DeleteResolverFixture(string root)
    {
        var target = Path.GetFullPath(root);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(target));
        Assert.StartsWith("owl-codex-resolver-", Path.GetFileName(target));
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("CODEX")]
    [InlineData(" codex ")]
    public void IsCodexProvider_AcceptsCodexAliases(string provider)
        => Assert.True(CodexAppServerSessionManager.IsCodexProvider(provider));

    [Theory]
    [InlineData("claude-code")]
    [InlineData("claude")]
    [InlineData("pi")]
    [InlineData("")]
    public void IsCodexProvider_RejectsOtherProviders(string provider)
        => Assert.False(CodexAppServerSessionManager.IsCodexProvider(provider));

    [Theory]
    [InlineData("codex app-server thread/resume: {\"code\":-32600,\"message\":\"thread abc already has an active writer\"}", true)]
    [InlineData("thread 01a03fda-07e0-7ba1-9d6b-4d87dcfcf458 already has an active writer", true)]
    [InlineData("codex app-server thread/resume: {\"code\":-32600,\"message\":\"invalid request\"}", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsThreadAlreadyLoadedError_DetectsWriterLock(string? message, bool expected)
        => Assert.Equal(expected, CodexAppServerSessionManager.IsThreadAlreadyLoadedError(message));

    [Fact]
    public void StaleQueuedWithoutNativeThread_CanBeStoppedExplicitly()
    {
        var now = new DateTime(2026, 10, 25, 14, 0, 0, DateTimeKind.Utc);
        var session = new OwlAgents.BaseTypes.Entities.Agents.AgentSessionData
        {
            Status = OwlAgents.BaseTypes.Enums.Agents.SessionStatus.Queued,
            CreatedAt = now.AddDays(-30),
            ExternalSessionId = null
        };
        Assert.True(CodexAppServerSessionManager.IsStaleQueuedWithoutThread(session, now));
        session.CreatedAt = now.AddHours(-1);
        Assert.False(CodexAppServerSessionManager.IsStaleQueuedWithoutThread(session, now));
        session.CreatedAt = now.AddDays(-30);
        session.ExternalSessionId = "real-native-thread";
        Assert.False(CodexAppServerSessionManager.IsStaleQueuedWithoutThread(session, now));
        session.ExternalSessionId = null;
        session.Status = OwlAgents.BaseTypes.Enums.Agents.SessionStatus.Running;
        Assert.False(CodexAppServerSessionManager.IsStaleQueuedWithoutThread(session, now));
        session.Status = OwlAgents.BaseTypes.Enums.Agents.SessionStatus.Idle;
        Assert.False(CodexAppServerSessionManager.IsStaleQueuedWithoutThread(session, now));
        session.Status = OwlAgents.BaseTypes.Enums.Agents.SessionStatus.Queued;
        session.CreatedAt = default;
        Assert.False(CodexAppServerSessionManager.IsStaleQueuedWithoutThread(session, now));
    }

    [Fact]
    public void ReadFileChanges_ExtractsEveryFileInOrder()
    {
        using var doc = JsonDocument.Parse(
            """{"type":"fileChange","id":"item-1","changes":[{"path":"src/a.cs","kind":"update","diff":"@@ -1 +1 @@\n-a\n+b"},{"path":"src/b.cs","kind":"add","diff":"@@ -0,0 +1 @@\n+x"}]}""");

        var changes = CodexAppServerSessionManager.ReadFileChanges(doc.RootElement);

        Assert.Equal(2, changes.Count);
        Assert.Equal(["src/a.cs", "src/b.cs"], changes.Select(change => change.Path));
        Assert.Equal(["update", "add"], changes.Select(change => change.Kind));
    }

    [Fact]
    public void ReasoningSummaryParts_ExtractsOnlyReadableSummarySections()
    {
        using var doc = JsonDocument.Parse(
            """{"type":"reasoning","summary":[{"type":"summary_text","text":"**First step**"},{"type":"summary_text","text":"**Next step**"}],"content":[{"type":"reasoning_text","text":"private reasoning"}]}""");

        var parser = typeof(CodexAppServerSessionManager).GetMethod(
            "ReadReasoningSummaryParts", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = (IReadOnlyList<string>)parser.Invoke(null, [doc.RootElement])!;

        Assert.Equal(["**First step**", "**Next step**"], result);
    }

    [Fact]
    public void ReasoningSummaryParts_DoesNotUseRawReasoning()
    {
        using var doc = JsonDocument.Parse(
            """{"type":"reasoning","content":[{"type":"reasoning_text","text":"private reasoning"}]}""");

        var parser = typeof(CodexAppServerSessionManager).GetMethod(
            "ReadReasoningSummaryParts", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = (IReadOnlyList<string>)parser.Invoke(null, [doc.RootElement])!;

        Assert.Empty(result);
    }
}
