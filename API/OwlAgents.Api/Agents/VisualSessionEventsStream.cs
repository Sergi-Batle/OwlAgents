using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.Api.Agents;

// Metadata invalidations only; clients reread /sessions after ready/resync or an entity change.
// No replay of pixels, URLs, titles, owner identity, lease credentials or journal content.
internal static class VisualSessionEventsStream
{
    private static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(15);
    // Authority only: no polling CORE snapshots, SQL, browsers or runtime discovery.
    private static readonly TimeSpan AuthorityCheckEvery = TimeSpan.FromMilliseconds(250);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task WriteAsync(HttpContext http, IVisualSessionManager? manager,
        VisualSessionEndpoints.VisualScope scope, IHostApplicationLifetime lifetime, CancellationToken requestAborted)
    {
        VisualSessionEndpoints.NoStore(http);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(requestAborted,
            lifetime.ApplicationStopping);
        var ct = stopping.Token;
        var credential = http.Features.Get<IVisualApiKeyLease>();
        // Original-handler leases are revalidated read-only. Other trusted host auth schemes
        // (e.g. existing synthetic tests) retain Wave12's caller/grant gates, never gain a role.
        if (credential is not null && !await credential.RefreshAsync(ct)) return;

        // Register atomically in CORE BEFORE ready (and before starting the response).
        // Disabled mode neither resolves a manager nor allocates any CORE subscription.
        VisualSessionSubscription? subscription = null;
        var snapshot = VisualSessionEndpoints.ReadScopedSnapshot(scope, manager);
        try
        {
            if (snapshot.Enabled && manager is not null)
                subscription = manager.SubscribeScoped(scope.OwnerUserId, scope.WorkspaceId);
        }
        catch (InvalidOperationException)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            http.Response.Headers.RetryAfter = "15";
            return;
        }
        using var ownedSubscription = subscription;

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Response.Headers.ContentEncoding = "identity";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        using var timer = new PeriodicTimer(AuthorityCheckEvery);
        var lastKeepAlive = Stopwatch.GetTimestamp();
        bool Current() => VisualSessionEndpoints.IsCurrent(http, scope, manager);
        IAsyncEnumerator<VisualChanges>? reader = null;
        Task<bool>? pending = null;
        var credentialMonitor = MonitorCredential();
        try
        {
            var cursor = subscription?.Initial.Cursor ?? snapshot.Version;
            // OnStarting can reload flags/grants. Run it before constructing an enabled ready,
            // then recheck authority at each emission (including within a multi-entity batch).
            await http.Response.StartAsync(ct);
            if (subscription is not null && !Current()) return;
            if (!await WriteEventAsync(http, "ready", new
            {
                schema = VisualContract.Schema, ts = DateTimeOffset.UtcNow,
                serverGeneration = subscription?.Initial.ServerGeneration ?? snapshot.ServerGeneration,
                version = cursor, workspaceId = scope.WorkspaceId,
                enabled = subscription is not null, readOnly = true,
                capture = new VisualCapture()
            }, ct, subscription is null ? null : Current)) return;

            // Initial is the atomic bootstrap boundary, not a historical replay. Ready asks the
            // client to read a snapshot; all mutations AFTER Initial.Cursor remain subscribed.
            // A reconnect also starts here: Last-Event-ID is intentionally not a replay promise.
            if (subscription?.Initial.ResyncRequired == true)
                if (!await WriteEventAsync(http, "resync", new { reason = "SNAPSHOT_REQUIRED", version = cursor }, ct, Current)) return;
            if (subscription is not null)
            {
                reader = subscription.ReadAllAsync(ct).GetAsyncEnumerator(ct);
                pending = reader.MoveNextAsync().AsTask();
            }
            var tick = timer.WaitForNextTickAsync(ct).AsTask();
            while (!ct.IsCancellationRequested)
            {
                if (pending is null || await Task.WhenAny(pending, tick) == tick)
                {
                    if (!await tick) return;
                    if (subscription is not null && !Current()) return;
                    if (Stopwatch.GetElapsedTime(lastKeepAlive) >= KeepAliveEvery)
                    {
                        await http.Response.WriteAsync(": keep-alive\n\n", ct);
                        await http.Response.Body.FlushAsync(ct);
                        lastKeepAlive = Stopwatch.GetTimestamp();
                    }
                    tick = timer.WaitForNextTickAsync(ct).AsTask();
                    continue;
                }
                if (!await pending) return;
                pending = null;
                var batch = reader!.Current;
                // A reload may revoke a grant while this connection is open. Never emit the
                // queued invalidation after revocation; reconnect must resolve authority again.
                if (!Current()) return;
                if (batch.ResyncRequired)
                {
                    cursor = Math.Max(cursor, batch.Cursor);
                    if (!await WriteEventAsync(http, "resync", new { reason = "CURSOR_RESET", version = cursor }, ct, Current)) return;
                }
                else
                {
                    foreach (var change in batch.Changes)
                    {
                        if (!Current()) return;
                        if (change.Version <= cursor) continue;
                        cursor = change.Version;
                        var name = change.Kind switch
                        {
                            VisualEntityKind.Worker => "worker", VisualEntityKind.Run => "run",
                            VisualEntityKind.Window => "window", VisualEntityKind.Tab => "tab", _ => null
                        };
                        var validId = change.Kind == VisualEntityKind.Tab
                            ? change.EntityId is { Length: 24 } && change.EntityId.All(char.IsAsciiHexDigitLower)
                            : Guid.TryParseExact(change.EntityId, "N", out var id) && id != Guid.Empty && id.ToString("N") == change.EntityId;
                        if (name is null || !validId)
                        {
                            if (!await WriteEventAsync(http, "resync", new { reason = "INVALID_METADATA", version = cursor }, ct, Current)) return;
                            continue;
                        }
                        object payload = change.Kind switch
                        {
                            VisualEntityKind.Worker => new { workerId = change.EntityId, change.Version },
                            VisualEntityKind.Run => new { runId = change.EntityId, change.Version },
                            VisualEntityKind.Window => new { windowId = change.EntityId, change.Version },
                            _ => new { tabId = change.EntityId, change.Version }
                        };
                        if (!await WriteEventAsync(http, name, payload, ct, Current)) return;
                    }
                    cursor = Math.Max(cursor, batch.Cursor);
                }
                pending = reader.MoveNextAsync().AsTask();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Disconnect and shutdown are normal. Subscription is removed by Dispose.
        }
        finally
        {
            // Do not dispose an iterator concurrently with its pending MoveNextAsync.
            stopping.Cancel();
            await credentialMonitor;
            if (pending is not null)
            {
                try { await pending; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            if (reader is not null) await reader.DisposeAsync();
        }

        async Task MonitorCredential()
        {
            if (credential is null) return;
            using var clock = new PeriodicTimer(AuthorityCheckEvery);
            try
            {
                while (await clock.WaitForNextTickAsync(ct))
                    if (!await credential.RefreshAsync(ct)) { stopping.Cancel(); return; }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch { stopping.Cancel(); } // Validation unavailable is terminal, including blocked writes.
        }
    }

    private static async Task<bool> WriteEventAsync(HttpContext http, string eventName, object payload, CancellationToken ct,
        Func<bool>? authorized = null)
    {
        if (authorized?.Invoke() == false) return false;
        var json = JsonSerializer.Serialize(payload, payload.GetType(), JsonOptions);
        // Already initiated bytes cannot be recalled; no later event starts after an observed denial.
        await http.Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
        return true;
    }
}
