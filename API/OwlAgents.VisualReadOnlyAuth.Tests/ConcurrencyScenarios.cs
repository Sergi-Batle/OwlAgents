using System.Net;
using System.Text.Json;
using Check = OwlAgents.VisualMetadata.Tests.Check;
using Sse = OwlAgents.VisualMetadata.Tests.Sse;

namespace OwlAgents.VisualReadOnlyAuth.Tests;

/// <summary>
/// Concurrency safety of the ephemeral validation pool. The pool must never behave as a positive
/// authentication cache, never share authority between keys, and never attempt DML for a visual read.
/// Every assertion is offline: real handler/scheme, fake stores, TestServer, no SQL and no network.
/// </summary>
internal static class ConcurrencyScenarios
{
    internal static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        yield return ("concurrent_same_key_visual_gets_keep_one_original_lookup_each", async () => {
            await using var f = await Fixture.Start(); f.Create(); f.Store.PoisonTouch = true;
            var key = f.Store.Issue("alice");
            const int requests = 24;
            var responses = await Task.WhenAll(Enumerable.Range(0, requests)
                .Select(_ => f.Send("/api/v1/agents/visual/sessions?workspaceId=project-A", key)));
            try
            {
                foreach (var res in responses)
                {
                    Check.Equal(HttpStatusCode.OK, res.StatusCode, "concurrent original credential accepted");
                    using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    Check.Equal("alice", json.RootElement.GetProperty("ownerUserId").GetString()!, "authenticated owner per request");
                    Check.That(json.RootElement.GetProperty("enabled").GetBoolean(), "granted workspace stayed enabled under load");
                }
            }
            finally { foreach (var res in responses) res.Dispose(); }
            Check.Equal(requests, f.Store.Reads, "pool never replaces a request's own original SHA256 lookup");
            Check.Equal(requests, f.Store.KeyReads(key), "all lookups bound to the presented key hash");
            Check.Equal(0, f.Store.Touches, "no concurrent visual GET attempts LastSeen DML");
            Fixture.Evidence.Add(new { scenario = "concurrent_same_key", requests, originalLookups = f.Store.Reads, dmlTouches = f.Store.Touches });
        });
        yield return ("concurrent_distinct_keys_never_cross_authority", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true; f.Create("alice");
            // "alice" is granted in project-A; the synthetic owners deliberately are not.
            var owners = new[] { "alice", "bob" }.Concat(Enumerable.Range(0, 10).Select(i => $"synthetic-owner-{i:00}")).ToArray();
            var keys = owners.ToDictionary(owner => owner, owner => f.Store.Issue(owner));
            var work = owners.SelectMany(owner => Enumerable.Repeat(owner, 3))
                .Select(async owner => {
                    using var res = await f.Send("/api/v1/agents/visual/sessions?workspaceId=project-A", keys[owner]);
                    Check.Equal(HttpStatusCode.OK, res.StatusCode, "each distinct key authenticates as itself");
                    using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    var root = json.RootElement;
                    Check.Equal(owner, root.GetProperty("ownerUserId").GetString()!, "no owner identity bleed across pooled keys");
                    var granted = owner is "alice" or "bob";
                    Check.Equal(granted, root.GetProperty("enabled").GetBoolean(), "grant decided per authenticated owner, not per pool entry");
                    Check.Equal(granted ? "project-A" : "", root.GetProperty("workspaceId").GetString()!, "ungranted selector never falls back");
                    if (!granted) Check.Equal(0, root.GetProperty("runs").GetArrayLength(), "ungranted owner sees no CORE run");
                }).ToArray();
            await Task.WhenAll(work);
            Check.Equal(owners.Length * 3, f.Store.Reads, "one original lookup per concurrent request");
            foreach (var pair in keys) Check.Equal(3, f.Store.KeyReads(pair.Value), "per-key lookups isolated");
            Check.Equal(0, f.Store.Touches, "no DML for any concurrent visual read");
            Fixture.Evidence.Add(new { scenario = "concurrent_distinct_keys", keys = owners.Length, requests = owners.Length * 3, dmlTouches = f.Store.Touches });
        });
        yield return ("concurrent_streams_share_a_single_live_revalidation_select", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true; var key = f.Store.Issue("alice");
            const int streams = 6;
            var opened = new List<Sse>();
            try
            {
                foreach (var _ in Enumerable.Range(0, streams)) opened.Add(await f.Events(key));
                foreach (var stream in opened) await stream.Next();
                Check.Equal(streams, f.Store.Reads, "each SSE request still performed its own original lookup");
                f.Store.BeforeRead = (n, ct) => n > streams ? Task.Delay(100, ct) : Task.CompletedTask;
                await Check.Until(() => f.Store.Reads >= streams + 1);
                await Task.Delay(180);
                Check.Equal(streams + 1, f.Store.Reads, "one shared revalidation, not one poll per live stream");
                Check.Equal(0, f.Store.Touches, "coalesced revalidation is SELECT-only");
                Fixture.Evidence.Add(new { scenario = "concurrent_stream_coalescing", streams, initialLookups = streams, firstRenewalLookups = 1, dmlTouches = f.Store.Touches });
            }
            finally { foreach (var stream in opened) await stream.DisposeAsync(); }
        });
        yield return ("concurrent_streams_all_revoked_when_credential_disabled", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true; var key = f.Store.Issue("alice");
            const int streams = 5;
            var opened = new List<Sse>();
            try
            {
                foreach (var _ in Enumerable.Range(0, streams)) opened.Add(await f.Events(key));
                foreach (var stream in opened) await stream.Next();
                f.Store.Disable(key);
                // One observed rejection must revoke EVERY stream sharing the hash before the
                // next entity is emitted; only then is a later CORE change proof of revocation.
                using var denied = await f.Send("/api/v1/agents/visual/health?workspaceId=project-A", key);
                Check.Equal(HttpStatusCode.Unauthorized, denied.StatusCode, "fresh lookup sees the disabled row");
                f.Create();
                await Task.WhenAll(opened.Select(stream => stream.EndWithoutEntities(3500)));
                Check.Equal(0, f.Store.Touches, "revocation of many streams stays read-only");
                Fixture.Evidence.Add(new { scenario = "concurrent_shared_revocation", streams, laterEntities = 0, dmlTouches = f.Store.Touches });
            }
            finally { foreach (var stream in opened) await stream.DisposeAsync(); }
        });
        yield return ("concurrent_blocked_revalidation_denies_every_stream_without_stale_allow", async () => {
            await using var f = await Fixture.Start(captureLogs: true); f.Store.PoisonTouch = true; var key = f.Store.Issue("alice");
            const int streams = 4;
            var opened = new List<Sse>();
            try
            {
                foreach (var _ in Enumerable.Range(0, streams)) opened.Add(await f.Events(key));
                foreach (var stream in opened) await stream.Next();
                f.Store.BeforeRead = (n, ct) => n > streams ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask;
                // No CORE change yet: every stream must expire on its own because the shared
                // revalidation never answers, not because an entity was withheld.
                await Task.WhenAll(opened.Select(stream => stream.EndWithoutEntities(3500)));
                f.Create();
                await Task.WhenAll(opened.Select(stream => stream.EndWithoutEntities(600)));
                using var denied = await f.Send("/api/v1/agents/visual/sessions?workspaceId=project-A", key);
                Check.Equal(HttpStatusCode.Unauthorized, denied.StatusCode, "unavailable validation is denial for new requests too");
                var body = await denied.Content.ReadAsStringAsync();
                Check.That(!body.Contains(key) && !body.Contains("SELECT"), "no credential or store diagnostics leaked under load");
                Check.Equal(0, f.Store.Touches, "blocked revalidation never falls back to DML");
            }
            finally { f.Store.BeforeRead = null; foreach (var stream in opened) await stream.DisposeAsync(); }
        });
        yield return ("interleaved_valid_and_disabled_keys_stay_independent", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true; f.Create("alice");
            var good = f.Store.Issue("alice");
            var revoked = f.Store.Issue("alice"); f.Store.Disable(revoked);
            var work = Enumerable.Range(0, 20).Select(async i => {
                var useGood = i % 2 == 0;
                using var res = await f.Send("/api/v1/agents/visual/sessions?workspaceId=project-A", useGood ? good : revoked);
                Check.Equal(useGood ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, res.StatusCode,
                    "a revoked hash in the same partition neither grants nor poisons the valid one");
            }).ToArray();
            await Task.WhenAll(work);
            Check.Equal(10, f.Store.KeyReads(good), "valid key lookups unaffected by the revoked neighbour");
            Check.Equal(10, f.Store.KeyReads(revoked), "revoked key revalidated every request, never negatively cached away");
            Check.Equal(0, f.Store.Touches, "neither path attempts DML");
            Fixture.Evidence.Add(new { scenario = "interleaved_valid_revoked", requests = 20, validLookups = 10, revokedLookups = 10, dmlTouches = f.Store.Touches });
        });
        yield return ("pool_is_not_a_positive_cache_between_sequential_requests", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true; f.Create("alice");
            var key = f.Store.Issue("alice");
            for (var i = 0; i < 5; i++)
            {
                using var res = await f.Send("/api/v1/agents/visual/health?workspaceId=project-A", key);
                Check.Equal(HttpStatusCode.OK, res.StatusCode, "repeated reads keep working");
            }
            Check.Equal(5, f.Store.Reads, "no request was served from a cached authentication result");
            f.Store.Disable(key);
            using var afterRevoke = await f.Send("/api/v1/agents/visual/health?workspaceId=project-A", key);
            Check.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode, "revocation observed on the very next request");
            Check.Equal(6, f.Store.Reads, "denial also came from a fresh original lookup");
            Check.Equal(0, f.Store.Touches, "still no DML");
        });
        yield return ("concurrent_multiple_scopes_one_key_no_grant_or_run_bleed", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true;
            f.Create("alice", "project-A"); f.Create("alice", "project-B"); f.Create("alice", "project-B");
            var key = f.Store.Issue("alice", "visual.read, agents.read, extra.scope");
            var expected = new (string Workspace, bool Granted, int Runs)[]
                { ("project-A", true, 1), ("project-B", true, 2), ("project-C", false, 0) };
            var work = expected.SelectMany(c => Enumerable.Repeat(c, 4)).Select(async c => {
                using var res = await f.Send("/api/v1/agents/visual/sessions?workspaceId=" + c.Workspace, key);
                Check.Equal(HttpStatusCode.OK, res.StatusCode, "scope selection is not authentication");
                using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var root = json.RootElement;
                Check.Equal("alice", root.GetProperty("ownerUserId").GetString()!, "owner from the credential only");
                Check.Equal(c.Granted, root.GetProperty("enabled").GetBoolean(), "grant per requested workspace");
                Check.Equal(c.Granted ? c.Workspace : "", root.GetProperty("workspaceId").GetString()!, "no cross-workspace fallback");
                Check.Equal(c.Runs, root.GetProperty("runs").GetArrayLength(), "runs scoped to the granted workspace");
                foreach (var tab in root.GetProperty("tabs").EnumerateArray())
                    Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean(), "read-only auth never grants capture under load");
            }).ToArray();
            await Task.WhenAll(work);
            Check.Equal(expected.Length * 4, f.Store.Reads, "one original lookup per scoped concurrent request");
            Check.Equal(0, f.Store.Touches, "multi-scope concurrency stays read-only");
            Fixture.Evidence.Add(new { scenario = "concurrent_multi_scope", workspaces = expected.Length, requests = expected.Length * 4, dmlTouches = f.Store.Touches });
        });
        yield return ("concurrent_sessions_are_all_disposed_and_never_open_real_sql", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true; f.Create("alice");
            var keys = Enumerable.Range(0, 6).Select(_ => f.Store.Issue("alice")).ToArray();
            for (var wave = 0; wave < 3; wave++)
                await Task.WhenAll(keys.Select(async k => {
                    using var res = await f.Send("/api/v1/agents/visual/sessions?workspaceId=project-A", k);
                    Check.Equal(HttpStatusCode.OK, res.StatusCode, "wave authenticated");
                }));
            await Check.Until(() => f.Store.ActiveSessions == 0);
            Check.Equal(18, f.Store.Reads, "one lookup per request across all waves");
            Check.Equal(f.Store.Opens, f.Store.Disposals, "no validation session leaked under concurrency");
            Check.Equal(0, f.Sql.Opens, "offline guard: no real SQL connection was ever opened");
            Check.Equal(0, f.Store.Touches, "no DML");
            Fixture.Evidence.Add(new { scenario = "concurrent_session_lifecycle", waves = 3, requests = 18, storeOpens = f.Store.Opens, storeDisposals = f.Store.Disposals, realSqlOpens = f.Sql.Opens });
        });
    }
}
