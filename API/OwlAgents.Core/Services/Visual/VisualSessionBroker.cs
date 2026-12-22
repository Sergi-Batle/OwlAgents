namespace OwlAgents.Core.Services.Visual;

/// <summary>Bounded metadata cursor, owned by the manager. No background task, transport, frames or callbacks.</summary>
internal sealed class VisualSessionBroker(int capacity, int maxSubscriptions, Guid serverGeneration)
{
    private readonly Queue<(string Owner, string Workspace, VisualChange Change)> _events = new();
    private readonly Dictionary<Guid, (string Owner, string? Workspace, VisualSessionSubscription Subscription)> _subscriptions = new();
    private long _discardedThrough;

    // All access is serialized by VisualSessionManager's gate.
    internal void Publish(string owner, string workspace, VisualChange change)
    {
        _events.Enqueue((owner, workspace, change));
        while (_events.Count > capacity)
            _discardedThrough = _events.Dequeue().Change.Version;
        foreach (var subscriber in _subscriptions.Values)
            if (subscriber.Owner == owner && (subscriber.Workspace is null || subscriber.Workspace == workspace))
                subscriber.Subscription.Notify(change.Version);
    }

    internal VisualChanges Read(string owner, string? workspace, long afterVersion, long currentVersion)
    {
        var resync = afterVersion < _discardedThrough || afterVersion < 0 || afterVersion > currentVersion;
        var changes = resync ? [] : _events.Where(e => e.Owner == owner &&
                (workspace is null || e.Workspace == workspace) && e.Change.Version > afterVersion)
            .Select(e => e.Change).ToArray();
        return new(VisualContract.Schema, serverGeneration, currentVersion, resync, Array.AsReadOnly(changes));
    }

    internal VisualSessionSubscription Subscribe(string owner, string? workspace, long afterVersion, long currentVersion,
        Func<long, VisualChanges> read, Action<Guid> remove)
    {
        if (_subscriptions.Count >= maxSubscriptions)
            throw new InvalidOperationException("Visual subscription capacity reached.");
        var id = Guid.NewGuid();
        var subscription = new VisualSessionSubscription(Read(owner, workspace, afterVersion, currentVersion),
            read, () => remove(id));
        _subscriptions.Add(id, (owner, workspace, subscription));
        return subscription;
    }

    internal void Remove(Guid id) => _subscriptions.Remove(id);
}
