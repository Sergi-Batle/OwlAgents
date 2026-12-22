using System.Text.Json;
using OwlAgents.Core.Services.Visual;
using Xunit;

namespace OwlAgents.Tests.Unit.Visual;

public sealed class VisualScopedProjectionTests
{
    [Fact]
    public void ProjectionFiltersEveryCollectionInCoreBeforeSerialization()
    {
        using var f = new SyntheticVisualFixture();
        var own = f.Create();
        var otherWorkspace = f.Command() with { WorkspaceId = "workspace-b" };
        var foreign = f.Command();
        Assert.True(f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(), otherWorkspace).IsSuccess);
        Assert.True(f.Manager.CreateSyntheticRun("foreign-owner", Guid.NewGuid(), foreign).IsSuccess);
        var snapshot = f.Manager.SnapshotScoped(f.Owner, "synthetic");
        Assert.Equal(f.Owner, snapshot.OwnerUserId);
        Assert.Equal("synthetic", snapshot.WorkspaceId);
        Assert.Single(snapshot.Workers);
        Assert.Single(snapshot.Windows);
        var run = Assert.Single(snapshot.Runs);
        var tab = Assert.Single(snapshot.Tabs);
        Assert.Equal(f.Owner, run.OwnerUserId);
        Assert.Equal("synthetic", run.WorkspaceId);
        Assert.Equal(own.RunId, run.RunId);
        Assert.Equal(run.RunId, tab.RunId);
        Assert.Equal(run.BrowserEpoch, tab.BrowserEpoch);
        Assert.False(tab.Capture.Allowed);
        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(f.Owner, doc.RootElement.GetProperty("runs")[0].GetProperty("ownerUserId").GetString());
        Assert.Equal("synthetic", doc.RootElement.GetProperty("runs")[0].GetProperty("workspaceId").GetString());
        foreach (var hidden in new[] { foreign.RunId.ToString(), foreign.TargetId, "foreign-owner",
                     otherWorkspace.RunId.ToString(), otherWorkspace.TargetId, "workspace-b" })
            Assert.DoesNotContain(hidden, json);
        Assert.Equal(404, f.Manager.GetTabScoped("foreign-owner", "synthetic", tab.TabId).StatusCode);
        Assert.Equal(404, f.Manager.GetTabScoped(f.Owner, "workspace-b", tab.TabId).StatusCode);
        Assert.Equal(404, f.Manager.GetRunScoped("foreign-owner", "synthetic", own.RunId).StatusCode);
        Assert.Equal(404, f.Manager.GetRunScoped(f.Owner, "workspace-b", own.RunId).StatusCode);
        Assert.Equal(200, f.Manager.GetTabScoped(f.Owner, "synthetic", tab.TabId).StatusCode);
        Assert.Equal(200, f.Manager.GetRunScoped(f.Owner, "synthetic", own.RunId).StatusCode);
    }

    [Fact]
    public async Task ScopedFeedNeverNotifiesOrReturnsAnotherWorkspaceOrOwner()
    {
        using var f = new SyntheticVisualFixture();
        using var subscription = f.Manager.SubscribeScoped(f.Owner, "synthetic");
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        var pending = reader.MoveNextAsync().AsTask();
        Assert.True(f.Manager.CreateSyntheticRun(f.Owner, Guid.NewGuid(),
            f.Command() with { WorkspaceId = "workspace-b" }).IsSuccess);
        Assert.True(f.Manager.CreateSyntheticRun("foreign-owner", Guid.NewGuid(), f.Command()).IsSuccess);
        Assert.False(pending.IsCompleted);
        Assert.Empty(f.Manager.ChangesScoped(f.Owner, "synthetic", 0).Changes);
        var own = f.Create();
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(4, reader.Current.Changes.Count);
        Assert.Contains(reader.Current.Changes, c => c.EntityId == own.RunId.ToString("N"));
        Assert.All(reader.Current.Changes, c => Assert.True(c.Version > 8));
    }

    [Fact]
    public void ScopedDefaultsEmptyAndRetiredTabsAre404()
    {
        using var f = new SyntheticVisualFixture();
        Assert.Empty(new VisualSessionManager().SnapshotScoped(f.Owner, "synthetic").Runs);
        var own = f.Create();
        var tab = Assert.Single(f.Manager.SnapshotScoped(f.Owner, "synthetic").Tabs);
        f.Manager.WorkerLost(f.Owner, Guid.NewGuid(), own.RunId);
        Assert.Equal(404, f.Manager.GetTabScoped(f.Owner, "synthetic", tab.TabId).StatusCode);
        Assert.Single(f.Manager.SnapshotScoped(f.Owner, "synthetic").Runs);
        Assert.Empty(f.Manager.SnapshotScoped(f.Owner, "synthetic").Tabs);
        Assert.Empty(f.Manager.SnapshotScoped(f.Owner, "https://invalid/scope").Runs);
    }
}
