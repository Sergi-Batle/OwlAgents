using System.Collections.Concurrent;
using System.Threading.Channels;

namespace OwlAgents.Core.Services.Agents;

// Coalesced wake-up hints only. SQL and its sequence cursor remain authoritative.
public sealed class AgentOutputSignal
{
    internal static AgentOutputSignal Shared { get; } = new();
    private readonly ConcurrentDictionary<Subscription, byte> _subscriptions = new();
    public Subscription Subscribe(string sessionId)
    {
        var subscription = new Subscription(sessionId, item => _subscriptions.TryRemove(item, out _));
        _subscriptions.TryAdd(subscription, 0);
        return subscription;
    }
    public void Pulse(string sessionId)
    {
        foreach (var subscription in _subscriptions.Keys)
            if (string.Equals(subscription.SessionId, sessionId, StringComparison.Ordinal)) subscription.Offer();
    }
    public sealed class Subscription : IDisposable
    {
        private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(
            new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
        private readonly Action<Subscription> _dispose;
        internal string SessionId { get; }
        internal Subscription(string sessionId, Action<Subscription> dispose) { SessionId = sessionId; _dispose = dispose; }
        internal void Offer() => _channel.Writer.TryWrite(0);
        public async Task WaitAsync(TimeSpan recoveryInterval, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(recoveryInterval);
            try { await _channel.Reader.ReadAsync(deadline.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        public void Dispose() { _dispose(this); _channel.Writer.TryComplete(); }
    }
}
