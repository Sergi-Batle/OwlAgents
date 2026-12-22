using System.Text.Json;
using OwlAgents.Core.Services.Visual;
using Xunit;

namespace OwlAgents.Tests.Unit.Visual;

public sealed class VisualJsonRunJournalTests
{
    [Fact]
    public void JournalIsExplicitRedactedAndUsesOnlyInjectedTempDirectory()
    {
        using var f = new SyntheticVisualFixture(journal: true);
        Assert.False(Directory.Exists(f.JournalRoot));
        var a = f.Create();
        f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), VisualSessionManagerTests.Observation(a) with {
            SafeRoute = "https://fixture.invalid/private?email=synthetic@example.invalid&otp=123456",
            Status = VisualTabStatus.TwoFactor, CaptureRequested = true });
        var files = Directory.GetFiles(f.JournalRoot, "*", SearchOption.AllDirectories);
        Assert.Equal(2, files.Length);
        Assert.All(files, path => Assert.Equal(".json", Path.GetExtension(path)));
        foreach (var path in files)
        {
            var json = File.ReadAllText(path);
            using var parsed = JsonDocument.Parse(json);
            Assert.Equal(new[] { "Schema", "RunId", "Version", "Status", "Reason", "StartedAt", "EndedAt" },
                parsed.RootElement.EnumerateObject().Select(p => p.Name));
            foreach (var secret in new[] { "synthetic@example", "123456", "https://", "private", a.TargetId,
                         a.BrowserContextId, a.BrowserEpoch, f.Owner.ToString(), "Capture", "SafeRoute" })
                Assert.DoesNotContain(secret, json);
        }
    }

    [Fact]
    public void ExistingVersionIsNeverClobberedAndFailureDoesNotPublishStateOrReceipt()
    {
        using var f = new SyntheticVisualFixture(journal: true);
        var a = f.Command();
        var directory = Path.Combine(f.JournalRoot, a.RunId.ToString("N"));
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, "00000000000000000002.json");
        File.WriteAllText(destination, "synthetic-sentinel");
        var key = Guid.NewGuid();
        var failed = f.Manager.CreateSyntheticRun(f.Owner, key, a);
        Assert.Equal(503, failed.StatusCode);
        Assert.Equal(VisualReason.JournalUnavailable, failed.Reason);
        Assert.Equal("synthetic-sentinel", File.ReadAllText(destination));
        Assert.Empty(f.Manager.Snapshot(f.Owner).Runs);
        Assert.Equal(0, f.Manager.Snapshot(f.Owner).Version);
        Assert.Empty(f.Manager.Changes(f.Owner, 0).Changes);
        Assert.Single(Directory.GetFiles(directory));
        File.Delete(destination);
        Assert.True(f.Manager.CreateSyntheticRun(f.Owner, key, a).IsSuccess);
    }

    [Fact]
    public void UnwritableJournalFailsBeforeInMemoryCommit()
    {
        using var f = new SyntheticVisualFixture();
        File.WriteAllText(f.JournalRoot, "synthetic-path-blocker");
        var manager = new VisualSessionManager(new() { EnableSyntheticMetadata = true }, new(f.JournalRoot));
        Assert.Equal(503, manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(), f.Command()).StatusCode);
        Assert.Empty(manager.Snapshot(f.Owner).Runs);
        Assert.Empty(manager.Changes(f.Owner, 0).Changes);
    }

    [Fact]
    public void ExactRetryDoesNotWriteAnotherJournalFile()
    {
        using var f = new SyntheticVisualFixture(journal: true);
        var command = f.Command();
        var key = Guid.NewGuid();
        var result = f.Manager.CreateSyntheticRun(f.Owner, key, command);
        Assert.Equal(result, f.Manager.CreateSyntheticRun(f.Owner, key, command));
        Assert.Single(Directory.GetFiles(f.JournalRoot, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public void JournalRequiresAnExplicitAbsolutePath()
    {
        Assert.Throws<ArgumentException>(() => new VisualJsonRunJournal("relative-journal"));
        Assert.Throws<ArgumentException>(() => new VisualJsonRunJournal(""));
    }
}
