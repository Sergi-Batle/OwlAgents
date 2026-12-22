using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OwlAgents.Core.Services.Visual;
using Xunit;

namespace OwlAgents.Tests.Unit.Visual;

public sealed class VisualSessionManagerTests
{
    [Fact]
    public void DefaultsAreDisabledAndDoNotTouchInjectedJournal()
    {
        using var fixture = new SyntheticVisualFixture();
        var manager = new VisualSessionManager(journal: new(fixture.JournalRoot));
        var command = fixture.Command();
        Assert.Equal(503, manager.CreateSyntheticRun(fixture.Owner, Guid.NewGuid(), command).StatusCode);
        Assert.Equal(503, manager.WorkerLost(fixture.Owner, Guid.NewGuid(), command.RunId).StatusCode);
        Assert.Equal(503, manager.ReportTargetPresence(fixture.Owner, Guid.NewGuid(), command.RunId, false).StatusCode);
        Assert.Equal(503, manager.TransitionRun(fixture.Owner, Guid.NewGuid(), command.RunId, VisualRunStatus.Open).StatusCode);
        Assert.Equal(503, manager.ObserveTab(fixture.Owner, Guid.NewGuid(), Observation(command)).StatusCode);
        Assert.False(manager.Snapshot(fixture.Owner).Enabled);
        Assert.Empty(manager.Snapshot(fixture.Owner).Runs);
        Assert.Empty(manager.Changes(fixture.Owner, 0).Changes);
        Assert.Equal(404, manager.GetRun(fixture.Owner, command.RunId).StatusCode);
        Assert.False(Directory.Exists(fixture.JournalRoot));
    }

    [Fact]
    public void SnapshotHasVersionedImmutableHierarchyAndStableHashedIdentity()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        var before = f.Manager.Snapshot(f.Owner);
        var worker = Assert.Single(before.Workers);
        var run = Assert.Single(before.Runs);
        var window = Assert.Single(before.Windows);
        var tab = Assert.Single(before.Tabs);
        Assert.Equal(VisualContract.Schema, before.Schema);
        Assert.Equal("synthetic", worker.RuntimeKind);
        Assert.Equal(command.WorkerId, run.WorkerId);
        Assert.Equal(command.WindowId, tab.WindowId);
        Assert.Equal(command.RunId, tab.RunId);
        Assert.Equal(tab.TabId, window.ActiveTabId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            command.BrowserEpoch + ":" + command.TargetId)))[..24], tab.TabId);
        Assert.True(worker.Version < run.Version && run.Version < window.Version && window.Version < tab.Version);
        Assert.False(window.Composited);
        Assert.Null(tab.Focus.HasFocus);
        Assert.IsAssignableFrom<System.Collections.IList>(before.Runs);
        Assert.Throws<NotSupportedException>(() => ((IList<VisualRunDto>)before.Runs).Clear());
        Assert.True(f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), command.RunId, VisualRunStatus.Open).IsSuccess);
        var after = f.Manager.Snapshot(f.Owner);
        Assert.Equal(VisualRunStatus.Opening, Assert.Single(before.Runs).Status);
        Assert.True(Assert.Single(after.Runs).Version > run.Version);
        Assert.Equal(tab.TabId, Assert.Single(after.Tabs).TabId);
    }

    [Fact]
    public void EveryRunOperationHidesForeignOwnerAs404()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        var foreign = "another-owner";
        Assert.Equal(f.Manager.GetRun(foreign, Guid.NewGuid()), f.Manager.GetRun(foreign, command.RunId));
        Assert.Equal(404, f.Manager.CreateSyntheticRun(foreign, Guid.NewGuid(), command).StatusCode);
        Assert.Equal(404, f.Manager.CreateSyntheticRun(foreign, Guid.NewGuid(),
            f.Command() with { WorkerId = command.WorkerId }).StatusCode);
        Assert.Equal(404, f.Manager.ObserveTab(foreign, Guid.NewGuid(), Observation(command)).StatusCode);
        Assert.Equal(404, f.Manager.TransitionRun(foreign, Guid.NewGuid(), command.RunId, VisualRunStatus.Closed).StatusCode);
        Assert.Equal(404, f.Manager.WorkerLost(foreign, Guid.NewGuid(), command.RunId).StatusCode);
        Assert.Equal(404, f.Manager.ReportTargetPresence(foreign, Guid.NewGuid(), command.RunId, false).StatusCode);
        Assert.Empty(f.Manager.Snapshot(foreign).Workers);
        Assert.Empty(f.Manager.Snapshot(foreign).Runs);
        Assert.Empty(f.Manager.Snapshot(foreign).Windows);
        Assert.Empty(f.Manager.Snapshot(foreign).Tabs);
        Assert.Empty(f.Manager.Changes(foreign, 0).Changes);
        Assert.Empty(f.Manager.Snapshot(string.Empty).Runs);
    }

    [Fact]
    public void RealStringOwnerIsOpaqueExactAndNeverExposedOrJournaled()
    {
        using var f = new SyntheticVisualFixture(journal: true);
        const string owner = "tenant/Owner:synthetic@example.invalid";
        var command = f.Command();
        var key = Guid.NewGuid();
        Assert.True(f.Manager.CreateSyntheticRun(owner, key, command).IsSuccess);
        Assert.Equal(200, f.Manager.GetRun(owner, command.RunId).StatusCode);
        Assert.Equal(404, f.Manager.GetRun(owner.ToLowerInvariant(), command.RunId).StatusCode);
        Assert.Equal(404, f.Manager.GetRun(" " + owner, command.RunId).StatusCode);
        Assert.Empty(f.Manager.Snapshot(f.Owner).Runs);
        Assert.Empty(f.Manager.Changes(f.Owner, 0).Changes);
        Assert.DoesNotContain(owner, JsonSerializer.Serialize(f.Manager.Snapshot(owner)));
        foreach (var path in Directory.GetFiles(f.JournalRoot, "*.json", SearchOption.AllDirectories))
            Assert.DoesNotContain(owner, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("owner\nother")]
    public void InvalidStringOwnersAreRejectedWithoutNormalization(string? owner)
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Command();
        Assert.Equal(400, f.Manager.CreateSyntheticRun(owner!, Guid.NewGuid(), command).StatusCode);
        Assert.Equal(404, f.Manager.GetRun(owner!, command.RunId).StatusCode);
        Assert.Empty(f.Manager.Snapshot(owner!).Runs);
        Assert.Throws<ArgumentException>(() => f.Manager.Subscribe(owner!));
    }

    [Fact]
    public void IdempotencyIsOwnerScopedDetectsConflictsAndDoesNotReemit()
    {
        using var f = new SyntheticVisualFixture();
        var key = Guid.NewGuid();
        var command = f.Command();
        var first = f.Manager.CreateSyntheticRun(f.Owner, key, command);
        Assert.Equal(first, f.Manager.CreateSyntheticRun(f.Owner, key, command));
        Assert.Equal(4, f.Manager.Snapshot(f.Owner).Version);
        Assert.Equal(409, f.Manager.CreateSyntheticRun(f.Owner, key, f.Command()).StatusCode);
        Assert.Equal(409, f.Manager.WorkerLost(f.Owner, key, command.RunId).StatusCode);
        Assert.True(f.Manager.CreateSyntheticRun("another-owner", key, f.Command()).IsSuccess);
        Assert.Equal(4, f.Manager.Changes(f.Owner, 0).Changes.Count);
        var transitionKey = Guid.NewGuid();
        var opened = f.Manager.TransitionRun(f.Owner, transitionKey, command.RunId, VisualRunStatus.Open);
        Assert.Equal(opened, f.Manager.TransitionRun(f.Owner, transitionKey, command.RunId, VisualRunStatus.Open));
    }

    [Fact]
    public void ConcurrentDuplicateRequestsCommitOneTransaction()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Command();
        var key = Guid.NewGuid();
        var results = new VisualResult<VisualRunDto>[32];
        Parallel.For(0, results.Length, i => results[i] = f.Manager.CreateSyntheticRun(f.Owner, key, command));
        Assert.All(results, result => Assert.Equal(results[0], result));
        Assert.Single(f.Manager.Snapshot(f.Owner).Runs);
        Assert.Equal(4, f.Manager.Snapshot(f.Owner).Version);
    }

    [Fact]
    public void IdentityCollisionsNeverAdoptAnotherWorkerOrContext()
    {
        using var f = new SyntheticVisualFixture();
        var a = f.Create();
        var b = f.Command();
        foreach (var command in new[] { b with { WorkerId = a.WorkerId }, b with { WindowId = a.WindowId },
                     b with { BrowserEpoch = a.BrowserEpoch }, b with { BrowserContextId = a.BrowserContextId },
                     b with { LeaseId = a.LeaseId } })
            Assert.Equal(409, f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(), command).StatusCode);
        Assert.True(f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(), b with { TargetId = a.TargetId }).IsSuccess);
        Assert.Equal(2, f.Manager.Snapshot(f.Owner).Tabs.Select(t => t.TabId).Distinct().Count());
    }

    [Theory]
    [InlineData("https://user:secret@host:9222/path")]
    [InlineData("epoch?token=secret")]
    [InlineData("../parent")]
    [InlineData("")]
    public void InvalidManifestIdentifiersAreRejected(string unsafeId)
    {
        using var f = new SyntheticVisualFixture();
        Assert.Equal(400, f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(),
            f.Command() with { BrowserEpoch = unsafeId }).StatusCode);
        Assert.Empty(f.Manager.Snapshot(f.Owner).Runs);
    }

    [Fact]
    public void CaptureRequestsAndUnknownStatesFailClosed()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        Assert.True(f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), Observation(command) with {
            CaptureRequested = true, SafeRoute = "dashboard", Readiness = VisualReadiness.Ready,
            Focus = new(true, true) }).IsSuccess);
        var tab = Assert.Single(f.Manager.Snapshot(f.Owner).Tabs);
        Assert.False(tab.Capture.Allowed);
        Assert.Equal("NONE", tab.Capture.Mode);
        Assert.Equal("DENIED_CAPTURE", tab.StreamState);
        Assert.Equal(VisualReason.P0NoGo, tab.Capture.Reason);
        var result = f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), Observation(command) with {
            Status = (VisualTabStatus)999, SafeRoute = "https://secret/?token=private" });
        Assert.Equal(VisualReason.UnknownState, result.Value!.Reason);
        tab = Assert.Single(f.Manager.Snapshot(f.Owner).Tabs);
        Assert.Equal(VisualTabStatus.Blocked, tab.Status);
        Assert.Null(tab.SafeRoute);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(f.Manager.Snapshot(f.Owner)));
    }

    [Fact]
    public void UnknownReadinessAndRunStatusPreserveInsteadOfProceeding()
    {
        using var f = new SyntheticVisualFixture();
        var a = f.Create();
        Assert.Equal(VisualReason.UnknownState, f.Manager.ObserveTab(f.Owner, Guid.NewGuid(),
            Observation(a) with { Readiness = (VisualReadiness)999 }).Value!.Reason);
        var b = f.Create();
        Assert.Equal(VisualReason.UnknownState, f.Manager.TransitionRun(f.Owner, Guid.NewGuid(),
            b.RunId, (VisualRunStatus)999).Value!.Reason);
    }

    [Fact]
    public void TwoFactorIsMetadataOnlyAndDoesNotBlockAnotherRun()
    {
        using var f = new SyntheticVisualFixture();
        var a = f.Create();
        var b = f.Create();
        var result = f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), Observation(a) with {
            Status = VisualTabStatus.TwoFactor, CaptureRequested = true });
        Assert.Equal(VisualRunStatus.Preserved, result.Value!.Status);
        Assert.Equal(VisualReason.AwaitingTwoFactor, result.Value.Reason);
        Assert.Equal(409, f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), a.RunId, VisualRunStatus.Open).StatusCode);
        Assert.True(f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), b.RunId, VisualRunStatus.Open).IsSuccess);
        Assert.All(f.Manager.Snapshot(f.Owner).Tabs, tab => Assert.False(tab.Capture.Allowed));
    }

    [Theory]
    [InlineData("epoch")]
    [InlineData("target")]
    [InlineData("context")]
    [InlineData("generation")]
    [InlineData("lease")]
    public void ManifestMismatchRetiresViewButKeepsDossier(string field)
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        var observation = Observation(command);
        observation = field switch {
            "epoch" => observation with { BrowserEpoch = "different-epoch" },
            "target" => observation with { TargetId = "different-target" },
            "generation" => observation with { Generation = command.Generation + 1 },
            "lease" => observation with { LeaseId = Guid.NewGuid() },
            _ => observation with { BrowserContextId = "different-context" }
        };
        var result = f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), observation);
        Assert.Equal(field switch {
            "epoch" => VisualReason.EpochChanged,
            "generation" => VisualReason.GenerationMismatch,
            "lease" => VisualReason.LeaseMismatch,
            _ => VisualReason.OwnershipUnverified
        }, result.Value!.Reason);
        var snapshot = f.Manager.Snapshot(f.Owner);
        Assert.Empty(snapshot.Tabs);
        Assert.Null(Assert.Single(snapshot.Windows).ActiveTabId);
        Assert.Single(snapshot.Runs);
        Assert.Equal(409, f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), Observation(command)).StatusCode);
    }

    [Fact]
    public void CloseRequiresEverySafetyFactToBeExplicitAndTerminalStatesCannotReopen()
    {
        using var f = new SyntheticVisualFixture();
        var a = f.Create();
        var preserved = f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), a.RunId, VisualRunStatus.Closed,
            new(CoverageFinalized: true, Modal: false, Draft: false, TwoFactor: false, Unload: false));
        Assert.Equal(VisualRunStatus.Preserved, preserved.Value!.Status); // Unknown is still null.
        var b = f.Create();
        Assert.True(f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), b.RunId, VisualRunStatus.Open).IsSuccess);
        var closed = f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), b.RunId, VisualRunStatus.Closed,
            new(true, false, false, false, false, false));
        Assert.Equal(VisualRunStatus.Closed, closed.Value!.Status);
        Assert.NotNull(closed.Value.EndedAt);
        Assert.Equal(VisualReason.CoverageFinal, closed.Value.Reason);
        Assert.Equal(409, f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), b.RunId, VisualRunStatus.Open).StatusCode);
        Assert.Equal(409, f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), a.RunId, VisualRunStatus.Open).StatusCode);
    }

    [Fact]
    public void OpeningCannotSkipOpenEvenWithCleanCloseEvidence()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        Assert.Equal(VisualRunStatus.Preserved, f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), command.RunId,
            VisualRunStatus.Closed, new(true, false, false, false, false, false)).Value!.Status);
    }

    [Fact]
    public void PreservedTabObservationPreservesRunAndCannotResumeIt()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        Assert.Equal(VisualRunStatus.Preserved, f.Manager.ObserveTab(f.Owner, Guid.NewGuid(),
            Observation(command) with { Status = VisualTabStatus.Preserved }).Value!.Status);
        Assert.Equal(409, f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), Observation(command)).StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void EachUnsafeCloseFactPreserves(int unsafeFact)
    {
        using var f = new SyntheticVisualFixture();
        var a = f.Create();
        var e = new VisualCloseEvidence(unsafeFact != 0, unsafeFact == 1, unsafeFact == 2,
            unsafeFact == 3, unsafeFact == 4, unsafeFact == 5);
        Assert.Equal(VisualRunStatus.Preserved, f.Manager.TransitionRun(f.Owner, Guid.NewGuid(),
            a.RunId, VisualRunStatus.Closed, e).Value!.Status);
    }

    [Fact]
    public void WorkerLossIsLocalAndPreservesCrashDossier()
    {
        using var f = new SyntheticVisualFixture();
        var a = f.Create();
        var b = f.Create();
        Assert.Equal(VisualReason.WorkerGone, f.Manager.WorkerLost(f.Owner, Guid.NewGuid(), a.RunId).Value!.Reason);
        Assert.Equal(VisualRunStatus.Crashed, f.Manager.GetRun(f.Owner, a.RunId).Value!.Status);
        Assert.Equal(b.RunId, Assert.Single(f.Manager.Snapshot(f.Owner).Tabs).RunId);
    }

    [Fact]
    public void TwoConsecutiveMissingInventoriesRetireOnlyOwnedViewAndRetriesDoNotCountTwice()
    {
        using var f = new SyntheticVisualFixture();
        var a = f.Create();
        var key = Guid.NewGuid();
        f.Manager.ReportTargetPresence(f.Owner, key, a.RunId, false);
        f.Manager.ReportTargetPresence(f.Owner, key, a.RunId, false);
        Assert.Single(f.Manager.Snapshot(f.Owner).Tabs);
        f.Manager.ReportTargetPresence(f.Owner, Guid.NewGuid(), a.RunId, true);
        f.Manager.ReportTargetPresence(f.Owner, Guid.NewGuid(), a.RunId, false);
        Assert.Single(f.Manager.Snapshot(f.Owner).Tabs);
        var vanished = f.Manager.ReportTargetPresence(f.Owner, Guid.NewGuid(), a.RunId, false);
        Assert.Equal(VisualReason.Vanished, vanished.Value!.Reason);
        Assert.Empty(f.Manager.Snapshot(f.Owner).Tabs);
    }

    [Fact]
    public void BrokerOrdersDependenciesFiltersOwnersAndRequestsResyncOnOverflow()
    {
        using var f = new SyntheticVisualFixture(new() { EnableSyntheticMetadata = true, EventCapacity = 4 });
        var a = f.Create();
        var batch = f.Manager.Changes(f.Owner, 0);
        Assert.False(batch.ResyncRequired);
        Assert.Equal(new[] { VisualEntityKind.Worker, VisualEntityKind.Run, VisualEntityKind.Window,
            VisualEntityKind.Tab }, batch.Changes.Select(c => c.Kind));
        Assert.Equal(new long[] { 1, 2, 3, 4 }, batch.Changes.Select(c => c.Version));
        f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), a.RunId, VisualRunStatus.Open);
        Assert.True(f.Manager.Changes(f.Owner, 0).ResyncRequired);
        Assert.Empty(f.Manager.Changes(f.Owner, 0).Changes);
        Assert.False(f.Manager.Changes(f.Owner, batch.Cursor).ResyncRequired);
        Assert.True(f.Manager.Changes(f.Owner, -1).ResyncRequired);
        Assert.True(f.Manager.Changes(f.Owner, 999).ResyncRequired);
        Assert.Empty(f.Manager.Changes("another-owner", batch.Cursor).Changes);
    }

    [Fact]
    public void CapacityLimitsFailClosedAndStillPermitExactRetries()
    {
        using var f = new SyntheticVisualFixture(new() { EnableSyntheticMetadata = true, MaxWorkers = 1,
            MaxIdempotencyKeys = 1 });
        var command = f.Command();
        var key = Guid.NewGuid();
        var first = f.Manager.CreateSyntheticRun(f.Owner, key, command);
        Assert.Equal(429, f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(), f.Command()).StatusCode);
        Assert.Equal(429, f.Manager.WorkerLost(f.Owner, Guid.NewGuid(), command.RunId).StatusCode);
        Assert.Equal(first, f.Manager.CreateSyntheticRun(f.Owner, key, command));
    }

    [Fact]
    public void PreservedResourcesReserveWorkerCapacityUntilReportedLostAndDossiersStayBounded()
    {
        using var f = new SyntheticVisualFixture(new() { EnableSyntheticMetadata = true, MaxWorkers = 1,
            MaxRetainedRuns = 2 });
        var first = f.Create();
        f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), first.RunId, VisualRunStatus.Preserved);
        Assert.Equal(429, f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(), f.Command()).StatusCode);
        Assert.True(f.Manager.WorkerLost(f.Owner, Guid.NewGuid(), first.RunId).IsSuccess);
        var second = f.Create();
        f.Manager.WorkerLost(f.Owner, Guid.NewGuid(), second.RunId);
        Assert.Equal(2, f.Manager.Snapshot(f.Owner).Runs.Count);
        Assert.Equal(429, f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(), f.Command()).StatusCode);
    }

    [Fact]
    public void WireSerializationIsVersionedAndCannotContainFrameOrConnectionPayloads()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), Observation(command) with { SafeRoute = "bookings" });
        var json = JsonSerializer.Serialize(f.Manager.Snapshot(f.Owner), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"schema\":\"owl.visual.sessions/v1\"", json);
        Assert.Contains("\"status\":\"Opening\"", json);
        foreach (var forbidden in new[] { "webSocketDebuggerUrl", "http://", "https://", "ws://", "frameBytes", "password", "ownerUserId" })
            Assert.DoesNotContain(forbidden, json);
        Assert.Equal("bookings", JsonSerializer.Deserialize<VisualSessionsSnapshot>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Tabs[0].SafeRoute);
    }

    internal static ObserveVisualTab Observation(CreateVisualRun c) =>
        new(c.RunId, c.BrowserEpoch, c.TargetId, c.BrowserContextId, c.LeaseId, c.Generation, VisualTabStatus.Idle);
}

internal sealed class SyntheticVisualFixture : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "owl-visual-domain-" + Guid.NewGuid().ToString("N"));
    internal string JournalRoot => Path.Combine(Root, "journal");
    internal string Owner { get; } = "synthetic-owner-" + Guid.NewGuid().ToString("N");
    internal VisualSessionManager Manager { get; }

    internal SyntheticVisualFixture(VisualSessionOptions? options = null, bool journal = false)
    {
        Directory.CreateDirectory(Root);
        Manager = new(options ?? new() { EnableSyntheticMetadata = true }, journal ? new(JournalRoot) : null);
    }

    internal CreateVisualRun Command() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        "epoch-" + Guid.NewGuid().ToString("N"), "target-" + Guid.NewGuid().ToString("N"),
        "context-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), 1);

    internal CreateVisualRun Create()
    {
        var command = Command();
        Assert.True(Manager.CreateSyntheticRun(Owner, Guid.NewGuid(), command).IsSuccess);
        return command;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
