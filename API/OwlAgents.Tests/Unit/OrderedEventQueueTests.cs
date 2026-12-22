using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class OrderedEventQueueTests
{
    [Fact]
    public async Task OverflowSegmentsRotateAndAreReleasedAfterConsumption()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = 0;
        await using var queue = new OrderedEventQueue<string>(async value =>
        {
            await release.Task;
            Assert.Equal(next++, int.Parse(value.AsSpan(0, value.IndexOf('|'))));
        }, value => value.Length * 2L, maximumBytes: 4096);
        for (var i = 0; i < 1100; i++) queue.Enqueue(i + "|" + new string('x', 8192));
        Assert.True(queue.SpoolSegmentCount >= 2);
        Assert.InRange(queue.InMemoryBytes, 0, 4096);
        release.TrySetResult();
        await queue.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1100, next);
        Assert.Equal(0, queue.SpoolSegmentCount);
    }

    [Fact]
    public async Task BlockedSinkSpillsWithoutGrowingThePayloadQueueAndPreservesOrder()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new List<int>();
        await using var queue = new OrderedEventQueue<int>(async value =>
        {
            await release.Task;
            received.Add(value);
        }, _ => 1024, maximumRows: 4, maximumBytes: 4096);
        for (var i = 0; i < 10000; i++) queue.Enqueue(i);
        Assert.InRange(queue.InMemoryBytes, 0, 4096);
        Assert.Equal(10000, queue.PendingRows);
        Assert.False(queue.DrainAsync().IsCompleted);
        release.TrySetResult();
        await queue.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(Enumerable.Range(0, 10000), received);
        Assert.Equal(0, queue.PendingBytes);
    }

    [Fact]
    public async Task ConsumerFailureIsVisibleToWaitersAndFurtherAdmission()
    {
        var failure = new IOException("synthetic failure");
        var queue = new OrderedEventQueue<int>(_ => Task.FromException(failure), _ => 1);
        queue.Enqueue(1);
        await Assert.ThrowsAsync<IOException>(() => queue.DrainAsync());
        Assert.Throws<IOException>(() => queue.Enqueue(2));
        await Assert.ThrowsAsync<IOException>(async () => await queue.DisposeAsync());
    }
}
