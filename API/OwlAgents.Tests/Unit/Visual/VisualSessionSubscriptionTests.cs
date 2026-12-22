using OwlAgents.Core.Services.Visual;
using Xunit;

namespace OwlAgents.Tests.Unit.Visual;

public sealed class VisualSessionSubscriptionTests
{
    [Fact]
    public async Task SubscribeBeforeReadyKeepsEventsPublishedBeforeReaderStarts()
    {
        using var f = new SyntheticVisualFixture();
        using var subscription = f.Manager.Subscribe(f.Owner);
        Assert.Equal(0, subscription.Initial.Cursor);
        Assert.Empty(subscription.Initial.Changes);
        // Simulate a transaction while an adapter is still writing ready.
        var command = f.Create();
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var batch = reader.Current;
        Assert.False(batch.ResyncRequired);
        Assert.Equal(4, batch.Changes.Count);
        Assert.Equal(4, batch.Cursor);
        Assert.Equal(f.Manager.Snapshot(f.Owner).ServerGeneration, batch.ServerGeneration);
        Assert.Contains(batch.Changes, change => change.EntityId == command.RunId.ToString("N"));
    }

    [Fact]
    public async Task CoalescedNotificationsDeliverEveryRetainedVersionInOrder()
    {
        using var f = new SyntheticVisualFixture();
        var command = f.Create();
        using var subscription = f.Manager.Subscribe(f.Owner, 4);
        f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), command.RunId, VisualRunStatus.Open);
        f.Manager.ObserveTab(f.Owner, Guid.NewGuid(), VisualSessionManagerTests.Observation(command));
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(Enumerable.Range(5, 8).Select(i => (long)i), reader.Current.Changes.Select(c => c.Version));
        Assert.Equal(12, reader.Current.Cursor);
        using var cancellation = new CancellationTokenSource();
        // A separate subscription proves cancellation wakes a genuinely idle waiter without polling.
        using var idle = f.Manager.Subscribe(f.Owner, 12);
        await using var idleReader = idle.ReadAllAsync(cancellation.Token).GetAsyncEnumerator();
        var pending = idleReader.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task OverflowSignalsExplicitResyncInsteadOfSilentlyDroppingChanges()
    {
        using var f = new SyntheticVisualFixture(new() { EnableSyntheticMetadata = true, EventCapacity = 4 });
        using var subscription = f.Manager.Subscribe(f.Owner);
        var command = f.Create();
        f.Manager.TransitionRun(f.Owner, Guid.NewGuid(), command.RunId, VisualRunStatus.Open);
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(reader.Current.ResyncRequired);
        Assert.Empty(reader.Current.Changes);
        Assert.Equal(8, reader.Current.Cursor);
        Assert.Equal(VisualRunStatus.Open, Assert.Single(f.Manager.Snapshot(f.Owner).Runs).Status);
    }

    [Fact]
    public async Task ForeignOwnerNeitherReceivesIdsNorWakesWaiter()
    {
        using var f = new SyntheticVisualFixture();
        using var subscription = f.Manager.Subscribe("different-owner");
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        var pending = reader.MoveNextAsync().AsTask();
        f.Create();
        Assert.Empty(subscription.Initial.Changes);
        Assert.False(pending.IsCompleted);
        subscription.Dispose();
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task DisposeWakesIdleReaderIsIdempotentAndReleasesCapacity()
    {
        using var f = new SyntheticVisualFixture(new() { EnableSyntheticMetadata = true, MaxSubscriptions = 1 });
        var subscription = f.Manager.Subscribe(f.Owner);
        Assert.Throws<InvalidOperationException>(() => f.Manager.Subscribe(f.Owner));
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        var pending = reader.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        subscription.Dispose();
        subscription.Dispose();
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        using var replacement = f.Manager.Subscribe(f.Owner);
    }

    [Fact]
    public async Task DisabledManagerReturnsCompletedSubscriptionAndStartsNothing()
    {
        var manager = new VisualSessionManager();
        using var subscription = manager.Subscribe("authenticated-owner");
        Assert.Empty(subscription.Initial.Changes);
        await using var reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        Assert.False(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task OneSubscriptionRejectsConcurrentConsumers()
    {
        using var f = new SyntheticVisualFixture();
        using var subscription = f.Manager.Subscribe(f.Owner);
        using var cancellation = new CancellationTokenSource();
        await using var first = subscription.ReadAllAsync(cancellation.Token).GetAsyncEnumerator();
        var pending = first.MoveNextAsync().AsTask();
        await using var second = subscription.ReadAllAsync().GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.MoveNextAsync().AsTask());
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void InitialCursorIncludesBacklogAndRestartHasNewGeneration()
    {
        using var f = new SyntheticVisualFixture();
        f.Create();
        using var subscription = f.Manager.Subscribe(f.Owner);
        Assert.Equal(4, subscription.Initial.Changes.Count);
        Assert.Equal(4, subscription.Initial.Cursor);
        var restarted = new VisualSessionManager(new() { EnableSyntheticMetadata = true });
        Assert.True(restarted.CreateSyntheticRun(f.Owner, Guid.NewGuid(), f.Command()).IsSuccess);
        using var afterRestart = restarted.Subscribe(f.Owner, subscription.Initial.Cursor, subscription.Initial.ServerGeneration);
        Assert.NotEqual(subscription.Initial.ServerGeneration, afterRestart.Initial.ServerGeneration);
        Assert.Equal(subscription.Initial.Cursor, afterRestart.Initial.Cursor);
        Assert.True(afterRestart.Initial.ResyncRequired);
    }
}
