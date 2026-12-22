using System.Diagnostics.Metrics;
using System.Text.Json;

namespace OwlAgents.Core.Services.Agents;

// One consumer, bounded payload in RAM, temporary overflow segments when the sink stalls.
// Admission never waits on SQL, which is essential for multiplexed protocol readers.
internal sealed class OrderedEventQueue<T>(Func<T, Task> consume, Func<T, long> size,
    Action<Exception>? reportFailure = null, int maximumRows = 128, long maximumBytes = 1024 * 1024)
    : IAsyncDisposable
{
    private static readonly Meter Meter = new("OwlAgents.OrderedEvents");
    private static readonly Counter<long> Spilled = Meter.CreateCounter<long>("owl.events.spilled");
    private static readonly UpDownCounter<long> Pending = Meter.CreateUpDownCounter<long>("owl.events.pending.bytes");
    private readonly object _gate = new();
    private readonly Queue<Item> _memory = new();
    private readonly Queue<Segment> _segments = new();
    private readonly SortedDictionary<long, TaskCompletionSource> _waiters = new();
    private long _sequence, _completed, _memoryBytes, _pendingBytes;
    private Task? _worker;
    private Exception? _failure;
    private bool _closed;
    private sealed record Item(long Sequence, T Value, long Bytes);
    internal long InMemoryBytes { get { lock (_gate) return _memoryBytes; } }
    internal long PendingBytes { get { lock (_gate) return _pendingBytes; } }
    internal long PendingRows { get { lock (_gate) return _sequence - _completed; } }
    internal int SpoolSegmentCount { get { lock (_gate) return _segments.Count; } }

    public long Enqueue(T value)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_failure is not null) throw new IOException("Ordered event queue is unavailable.", _failure);
            var bytes = Math.Max(1, size(value));
            var item = new Item(_sequence + 1, value, bytes);
            if (_segments.Count == 0 && _memory.Count < maximumRows && _memoryBytes + bytes <= maximumBytes)
            {
                _memory.Enqueue(item);
                _memoryBytes += bytes;
            }
            else
            {
                // Only the overflow path serializes; normal streaming stays in memory.
                var payload = JsonSerializer.SerializeToUtf8Bytes(value);
                var segment = _segments.LastOrDefault();
                if (segment is null || segment.Stream.Length >= 4 * 1024 * 1024)
                {
                    segment = new Segment();
                    _segments.Enqueue(segment);
                }
                segment.Append(item.Sequence, bytes, payload);
                Spilled.Add(1);
            }
            _sequence = item.Sequence;
            _pendingBytes += bytes;
            Pending.Add(bytes);
            _worker ??= Task.Run(RunAsync);
            return item.Sequence;
        }
    }

    public Task DrainAsync() { lock (_gate) return WaitLocked(_sequence); }
    public Task WaitAsync(long sequence) { lock (_gate) return WaitLocked(sequence); }
    private Task WaitLocked(long sequence)
    {
        if (_failure is not null) return Task.FromException(_failure);
        if (sequence <= _completed) return Task.CompletedTask;
        if (!_waiters.TryGetValue(sequence, out var waiter))
            _waiters.Add(sequence, waiter = new(TaskCreationOptions.RunContinuationsAsynchronously));
        return waiter.Task;
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                Item item;
                lock (_gate)
                {
                    if (_memory.TryDequeue(out var memory))
                    {
                        item = memory;
                        _memoryBytes -= item.Bytes;
                    }
                    else if (_segments.TryPeek(out var segment))
                    {
                        item = segment.Read();
                        if (segment.ReadPosition == segment.Stream.Length)
                        {
                            _segments.Dequeue();
                            segment.Dispose();
                        }
                    }
                    else { _worker = null; return; }
                }
                await consume(item.Value).ConfigureAwait(false);
                lock (_gate)
                {
                    _completed = item.Sequence;
                    _pendingBytes -= item.Bytes;
                    Pending.Add(-item.Bytes);
                    foreach (var key in _waiters.Keys.TakeWhile(key => key <= _completed).ToArray())
                    {
                        _waiters[key].TrySetResult();
                        _waiters.Remove(key);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _failure = ex;
                foreach (var waiter in _waiters.Values) waiter.TrySetException(ex);
                _waiters.Clear();
                Pending.Add(-_pendingBytes);
                _pendingBytes = _memoryBytes = 0;
                _memory.Clear();
                while (_segments.TryDequeue(out var segment)) segment.Dispose();
            }
            reportFailure?.Invoke(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task drain;
        lock (_gate) { _closed = true; drain = WaitLocked(_sequence); }
        try { await drain.ConfigureAwait(false); }
        finally
        {
            lock (_gate) while (_segments.TryDequeue(out var segment)) segment.Dispose();
        }
    }

    private sealed class Segment : IDisposable
    {
        public FileStream Stream { get; } = new(Path.Combine(Path.GetTempPath(), $"owlagents-events-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        public long ReadPosition { get; private set; }
        public void Append(long sequence, long bytes, byte[] payload)
        {
            Stream.Position = Stream.Length;
            using var writer = new BinaryWriter(Stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(sequence);
            writer.Write(bytes);
            writer.Write(payload.Length);
            writer.Write(payload);
        }
        public Item Read()
        {
            Stream.Position = ReadPosition;
            using var reader = new BinaryReader(Stream, System.Text.Encoding.UTF8, leaveOpen: true);
            var sequence = reader.ReadInt64();
            var bytes = reader.ReadInt64();
            var count = reader.ReadInt32();
            var payload = reader.ReadBytes(count);
            if (payload.Length != count) throw new EndOfStreamException("Incomplete event spool segment.");
            ReadPosition = Stream.Position;
            return new Item(sequence, JsonSerializer.Deserialize<T>(payload)!, bytes);
        }
        public void Dispose() => Stream.Dispose();
    }
}
