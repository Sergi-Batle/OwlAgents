using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Api.Agents;

/// <summary>
/// Ephemeral, bounded, host/DB-partition/key scoped SELECT revalidation for live visual requests.
/// Every HTTP request STILL performs its own original lookup. Only subsequent live checks coalesce.
/// No background DB poller, negative-auth cache, plaintext credential, claims mutation or Touch.
/// </summary>
internal static class VisualApiKeyValidationPool
{
    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(2);
    private static readonly ConditionalWeakTable<IHostApplicationLifetime, HostPool> Hosts = new();

    internal static IVisualApiKeyLease? Attach(HttpContext http, IAgentApiKeyStore store, string hash,
        AgentApiClientData client, long checkedFrom)
    {
        var lifetime = http.RequestServices.GetRequiredService<IHostApplicationLifetime>();
        return Hosts.GetValue(lifetime, l => new HostPool(l.ApplicationStopping)).Attach(store, hash, Fingerprint(client), checkedFrom);
    }
    internal static void ObserveInvalid(HttpContext http, IAgentApiKeyStore store, string hash, long checkedFrom)
    {
        var lifetime = http.RequestServices.GetRequiredService<IHostApplicationLifetime>();
        if (Hosts.TryGetValue(lifetime, out var pool)) pool.ObserveInvalid(store.ValidationPartition, hash, checkedFrom);
    }
    private static string Fingerprint(AgentApiClientData client)
    {
        var scopes = (client.Scopes ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        // Collision-safe encoding; only authority fields, not display name/LastSeen/rate counters.
        var json = JsonSerializer.Serialize(new { client.ClientId, client.OwnerUserId, scopes });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    internal static async Task<AgentApiClientData?> ReadAsync(IAgentApiKeyStore store, string hash, CancellationToken ct)
    {
        var opening = store.OpenAsync(ct).AsTask();
        IAgentApiKeySession session;
        try { session = await opening.WaitAsync(ct); }
        catch
        {
            _ = DisposeLateOpening(opening); // A non-cooperative store must not leak a late connection.
            throw;
        }
        await using (session)
            return await session.GetByTokenHashAsync(hash, ct).WaitAsync(ct);
    }
    private static async Task DisposeLateOpening(Task<IAgentApiKeySession> opening)
    {
        try { await (await opening).DisposeAsync(); } catch { /* No credentials/errors go to logs. */ }
    }

    private sealed class HostPool(CancellationToken stopping)
    {
        private readonly ConditionalWeakTable<object, Partition> _partitions = new();
        internal IVisualApiKeyLease? Attach(IAgentApiKeyStore store, string hash, string fingerprint, long stamp)
            => _partitions.GetValue(store.ValidationPartition, _ => new Partition(stopping)).Attach(store, hash, fingerprint, stamp);
        internal void ObserveInvalid(object identity, string hash, long stamp)
        { if (_partitions.TryGetValue(identity, out var p)) p.ObserveInvalid(hash, stamp); }
    }
    private sealed class Partition(CancellationToken stopping)
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        internal IVisualApiKeyLease? Attach(IAgentApiKeyStore store, string hash, string fingerprint, long stamp)
        {
            lock (_gate)
            {
                if (stopping.IsCancellationRequested) return null;
                if (!_entries.TryGetValue(hash, out var entry))
                {
                    if (_entries.Count >= 128) return null;
                    _entries.Add(hash, entry = new(store, hash, stopping));
                }
                var epoch = entry.Observe(fingerprint, stamp);
                if (epoch is null) { if (entry.Users == 0) { _entries.Remove(hash); entry.Dispose(); } return null; }
                entry.Users++;
                return new Lease(entry, fingerprint, epoch.Value, () => Release(hash, entry));
            }
        }
        internal void ObserveInvalid(string hash, long stamp)
        { lock (_gate) if (_entries.TryGetValue(hash, out var entry)) entry.Invalidate(stamp); }
        private void Release(string hash, Entry entry)
        {
            lock (_gate)
            {
                if (--entry.Users != 0) return;
                _entries.Remove(hash); entry.Dispose();
            }
        }
    }

    private sealed class Entry(IAgentApiKeyStore store, string hash, CancellationToken stopping) : IDisposable
    {
        private readonly object _gate = new();
        private string? _fingerprint;
        private long _stamp, _epoch, _observation;
        private bool _valid, _disposed;
        private Task? _checking;
        private CancellationTokenSource? _queryStop;
        internal int Users;

        internal long? Observe(string fingerprint, long stamp)
        {
            lock (_gate)
            {
                if (_disposed || stopping.IsCancellationRequested || Stopwatch.GetElapsedTime(stamp) >= MaximumAge) return null;
                // A slower original lookup cannot overwrite a newer validation/revocation.
                if (stamp < _stamp) return Valid(fingerprint, _epoch) ? _epoch : null;
                if (!_valid || _fingerprint != fingerprint) _epoch++;
                _fingerprint = fingerprint; _stamp = stamp; _valid = true; _observation++;
                return _epoch;
            }
        }
        internal void Invalidate(long stamp)
        {
            lock (_gate)
            {
                if (_disposed || stamp < _stamp) return;
                _valid = false; _stamp = stamp; _epoch++; _observation++;
            }
        }
        internal bool IsCurrent(string expected, long epoch) { lock (_gate) return Valid(expected, epoch); }
        private bool Valid(string expected, long epoch) => !_disposed && !stopping.IsCancellationRequested && _valid &&
            _epoch == epoch && _fingerprint == expected && Stopwatch.GetElapsedTime(_stamp) < MaximumAge;

        internal async Task<bool> Refresh(string expected, long epoch, CancellationToken ct)
        {
            Task? pending;
            lock (_gate)
            {
                if (!Valid(expected, epoch)) return false;
                if (Stopwatch.GetElapsedTime(_stamp) < RefreshAfter) return true;
                if (_checking is null)
                {
                    var observation = _observation;
                    var from = Stopwatch.GetTimestamp();
                    var deadline = MaximumAge - Stopwatch.GetElapsedTime(_stamp);
                    var queryStop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    queryStop.CancelAfter(deadline);
                    _queryStop = queryStop;
                    _checking = Task.Run(() => Revalidate(observation, from, queryStop));
                }
                pending = _checking;
            }
            await pending.WaitAsync(ct);
            return IsCurrent(expected, epoch);
        }
        private async Task Revalidate(long observation, long from, CancellationTokenSource queryStop)
        {
            string? fingerprint = null;
            try
            {
                var client = await ReadAsync(store, hash, queryStop.Token);
                if (client is { IsEnabled: true }) fingerprint = Fingerprint(client);
            }
            catch { /* A failed/timed-out SELECT is denial, never stale-allow or a logged credential. */ }
            finally
            {
                lock (_gate)
                {
                    if (!_disposed && observation == _observation)
                    {
                        if (fingerprint is null || fingerprint != _fingerprint || Stopwatch.GetElapsedTime(from) >= MaximumAge)
                        { _valid = false; _epoch++; }
                        else { _valid = true; }
                        _stamp = from; _observation++;
                    }
                    _checking = null;
                    if (ReferenceEquals(_queryStop, queryStop)) _queryStop = null;
                }
                queryStop.Dispose();
            }
        }
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true; _valid = false; _epoch++;
                _queryStop?.Cancel();
            }
        }
    }
    private sealed class Lease(Entry entry, string expected, long epoch, Action release) : IVisualApiKeyLease
    {
        private int _retired, _disposed;
        public bool IsCurrent
        {
            get
            {
                if (Volatile.Read(ref _retired) != 0 || Volatile.Read(ref _disposed) != 0) return false;
                if (entry.IsCurrent(expected, epoch)) return true;
                Interlocked.Exchange(ref _retired, 1); return false;
            }
        }
        public async Task<bool> RefreshAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _retired) != 0 || Volatile.Read(ref _disposed) != 0) return false;
            if (!await entry.Refresh(expected, epoch, ct)) Interlocked.Exchange(ref _retired, 1);
            return IsCurrent;
        }
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) release(); }
        public override string ToString() => "Visual API-key validation lease (redacted)";
    }
}
