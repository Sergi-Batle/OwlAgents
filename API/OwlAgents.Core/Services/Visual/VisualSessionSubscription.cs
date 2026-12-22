using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace OwlAgents.Core.Services.Visual;

/// <summary>
/// Register before writing ready, deliver Initial, then enumerate ReadAllAsync. One consumer only.
/// Signals coalesce; the bounded version journal supplies changes or an explicit resync, never silent loss.
/// Dispose on disconnect; pass the linked request/application-stopping cancellation token to the reader.
/// </summary>
public sealed class VisualSessionSubscription : IDisposable
{
    private readonly Channel<long> _notifications = Channel.CreateBounded<long>(new BoundedChannelOptions(1) {
        SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest,
        AllowSynchronousContinuations = false
    });
    private readonly Func<long, VisualChanges> _read;
    private readonly Action _remove;
    private int _disposed;
    private int _enumerated;

    public VisualChanges Initial { get; }

    internal VisualSessionSubscription(VisualChanges initial, Func<long, VisualChanges> read, Action remove)
    {
        Initial = initial;
        _read = read;
        _remove = remove;
    }

    internal static VisualSessionSubscription Completed(VisualChanges initial)
    {
        var subscription = new VisualSessionSubscription(initial, _ => initial, () => { });
        subscription._notifications.Writer.TryComplete();
        return subscription;
    }

    internal void Notify(long version) => _notifications.Writer.TryWrite(version);

    public async IAsyncEnumerable<VisualChanges> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _enumerated, 1) != 0)
            throw new InvalidOperationException("A visual subscription permits exactly one consumer.");
        var cursor = Initial.Cursor;
        await foreach (var _ in _notifications.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var batch = _read(cursor);
            cursor = batch.Cursor;
            if (batch.ResyncRequired || batch.Changes.Count > 0) yield return batch;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _remove();
        _notifications.Writer.TryComplete();
    }
}
