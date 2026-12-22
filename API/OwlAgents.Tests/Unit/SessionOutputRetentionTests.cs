using System.Collections;
using System.Reflection;
using System.Text;
using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class SessionOutputRetentionTests
{
    [Fact]
    public async Task SealedMessagesReleaseTextWhileRejectingLateDuplicates()
    {
        var published = 0;
        await using var writer = new SessionOutputWriter("s", null, "test", (_, _) =>
        {
            Interlocked.Increment(ref published);
            return Task.CompletedTask;
        });
        for (var i = 0; i < 100; i++)
        {
            writer.AppendDelta($"m{i}", "agent", new string('x', 4096));
            await writer.Seal($"m{i}", "agent");
        }
        var before = published;
        writer.AppendDelta("m0", "agent", "late");
        await writer.Seal("m0", "agent", "duplicate");
        await writer.DrainAsync();
        Assert.Equal(before, published);

        var buffers = (IDictionary)typeof(SessionOutputWriter)
            .GetField("_messages", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(writer)!;
        foreach (var buffer in buffers.Values)
        {
            Assert.Equal(0, ((MessageTextFingerprint)buffer!.GetType().GetProperty("Accumulated")!.GetValue(buffer)!).Length);
            foreach (var field in new[] { "PendingChunk", "PendingDetail" })
                Assert.Equal(0, ((StringBuilder)buffer.GetType().GetProperty(field)!.GetValue(buffer)!).Length);
        }
    }

    [Fact]
    public async Task SealingOneMessageKeepsTheTimerForAnotherPendingStream()
    {
        var clock = new ManualClock();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var writer = new SessionOutputWriter("s", null, "test", (evt, _) =>
        {
            if (evt.MessageId == "second") second.TrySetResult();
            return Task.CompletedTask;
        }, timeProvider: clock);
        writer.AppendDelta("first", "agent", "a");
        writer.AppendDelta("second", "reasoning", "b");
        await writer.Seal("first", "agent");
        clock.Fire();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            _timers.Add(timer);
            return timer;
        }
        public void Fire() { foreach (var timer in _timers.ToArray()) timer.Fire(); }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        private bool _disposed;
        public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;
        public void Fire() { if (!_disposed) callback(state); }
        public void Dispose() => _disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
