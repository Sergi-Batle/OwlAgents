using System.Net;
using System.Security.Claims;
using System.Text.Json;
using OwlAgents.Api.Agents;
using Check = OwlAgents.VisualMetadata.Tests.Check;

namespace OwlAgents.VisualReadOnlyAuth.Tests;

internal static class Scenarios
{
    internal static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        foreach (var header in new[] { "Bearer", "X-Owl-Api-Key" })
            yield return ("original_scheme_visual_snapshot_health_touch_zero_" + header, async () => {
                await using var f = await Fixture.Start(); f.Create(); f.Store.PoisonTouch = true;
                var key = f.Store.Issue("alice");
                var snapshot = await f.Snapshot(key, apiKey: header != "Bearer");
                Check.That(snapshot.GetProperty("enabled").GetBoolean() && snapshot.GetProperty("runs").GetArrayLength() == 1, "not a disabled false-positive");
                using var health = await f.Send("/api/v1/agents/visual/health?workspaceId=project-A", key, header != "Bearer");
                Check.Equal(HttpStatusCode.OK, health.StatusCode, "original credential accepted for health");
                Check.Equal(2, f.Store.Reads, "each HTTP request performs original hash SELECT");
                Check.Equal(0, f.Store.Touches, "no Touch on opted-in visual GET");
                Check.That(f.Store.Client(key).LastSeenAt is null, "LastSeen unchanged");
                Fixture.Evidence.Add(new { scenario = "real_handler_visual_ro", header, originalLookups = f.Store.Reads, dmlTouches = f.Store.Touches, metadataEnabled = true });
            });
        yield return ("ordinary_v1_and_legacy_get_post_keep_touch_and_claims", async () => {
            await using var f = await Fixture.Start(); var key = f.Store.Issue("alice", " read.one, write.two ,read.one "); var row = f.Store.Client(key);
            foreach (var prefix in new[] { "/api/v1/agents", "/api/agents" })
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
            {
                using var res = await f.Send(prefix + "/ordinary", key, method: method);
                Check.Equal(HttpStatusCode.OK, res.StatusCode, "normal endpoint auth unchanged");
                using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()); var r = json.RootElement;
                Check.Equal(row.OwnerUserId, r.GetProperty("owner").GetString()!, "original owner");
                Check.Equal(row.ClientId, r.GetProperty("client").GetString()!, "original client id");
                Check.That(r.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).SequenceEqual(new[] { "read.one", "write.two", "read.one" }), "original scope split/order preserved");
                var types = r.GetProperty("claimTypes").EnumerateArray().Select(s => s.GetString()).ToArray();
                Check.That(types.Contains(ClaimTypes.NameIdentifier) && types.Contains(ClaimTypes.Name) && !types.Contains(ClaimTypes.Role), "no added read-only role/privilege");
            }
            Check.Equal(4, f.Store.Touches, "one best-effort Touch per normal request");
            Check.Equal(4, f.Store.Reads, "one original lookup per normal request");
            Check.That(f.Store.Client(key).LastSeenAt is not null, "normal LastSeen still updated in fake store");
            Fixture.Evidence.Add(new { scenario = "normal_auth_preserved", requests = 4, originalLookups = f.Store.Reads, dmlTouches = f.Store.Touches });
        });
        yield return ("normal_touch_failure_still_best_effort", async () => {
            await using var f = await Fixture.Start(); var key = f.Store.Issue("alice"); f.Store.PoisonTouch = true;
            using var res = await f.Send("/api/v1/agents/ordinary", key); Check.Equal(HttpStatusCode.OK, res.StatusCode, "normal Touch exception does not break auth");
            Check.Equal(1, f.Store.Touches, "normal Touch was attempted, not silently skipped");
        });
        foreach (var variant in new[] { "query", "header", "wrong-marked-endpoint" })
            yield return ("client_or_wrong_endpoint_cannot_opt_out_of_touch_" + variant, async () => {
                await using var f = await Fixture.Start(); var key = f.Store.Issue("alice");
                var path = variant == "wrong-marked-endpoint" ? "/api/v1/agents/not-visual" : "/api/v1/agents/ordinary?readOnly=true&skipTouch=true";
                using var req = Fixture.Request(path, key); if (variant == "header") req.Headers.Add("X-Visual-ReadOnly", "true");
                using var res = await f.Http.SendAsync(req); Check.Equal(HttpStatusCode.OK, res.StatusCode, "ordinary authorization unchanged");
                Check.Equal(1, f.Store.Touches, "trusted marker + exact routed GET required, not input opt-in");
            });
        yield return ("missing_server_marker_on_protected_path_denies_without_dml", async () => {
            await using var f = await Fixture.Start(mapMetadata: false); var key = f.Store.Issue("alice");
            using var res = await f.Send("/api/v1/agents/visual/sessions", key);
            Check.Equal(HttpStatusCode.Unauthorized, res.StatusCode, "unmarked protected GET denied, never implicit exemption");
            Check.Equal(0, f.Store.Reads, "no authority minted for wrong server endpoint"); Check.Equal(0, f.Store.Touches, "wrong wiring cannot cause metadata DML");
        });
        yield return ("wrong_routing_order_fails_closed_without_touch", async () => {
            await using var f = await Fixture.Start(badOrdering: true); var key = f.Store.Issue("alice");
            using var denied = await f.Send("/api/v1/agents/visual/sessions", key);
            Check.Equal(HttpStatusCode.Unauthorized, denied.StatusCode, "endpoint selection must precede auth");
            Check.Equal(0, f.Store.Touches, "no early metadata Touch");
            using var ordinary = await f.Send("/api/v1/agents/ordinary", key); Check.Equal(HttpStatusCode.OK, ordinary.StatusCode, "other auth remains unchanged");
            Check.Equal(1, f.Store.Touches, "ordinary early auth retains Touch");
        });
        foreach (var keyState in new[] { "missing", "unknown", "disabled", "disabled-row-from-bad-store" })
            yield return ("ro_requires_original_enabled_credential_" + keyState, async () => {
                await using var f = await Fixture.Start(requireApiKey: false); f.Create("owl");
                var key = keyState == "missing" ? null : keyState == "unknown" ? "synthetic-unknown" : f.Store.Issue("alice");
                if (keyState.StartsWith("disabled")) { f.Store.Disable(key!); f.Store.ReturnDisabled = keyState.EndsWith("bad-store"); }
                using var res = await f.Send("/api/v1/agents/visual/sessions", key);
                Check.Equal(HttpStatusCode.Unauthorized, res.StatusCode, "no anonymous fallback or enabled-key bypass"); Check.Equal(0, f.Store.Touches, "invalid key no DML");
            });
        yield return ("bearer_precedence_does_not_fallback_to_valid_api_key", async () => {
            await using var f = await Fixture.Start(); var key = f.Store.Issue("alice");
            using var req = Fixture.Request("/api/v1/agents/visual/sessions", "synthetic-invalid-bearer"); req.Headers.Add(AgentApiKeyHandler.ApiKeyHeader, key);
            using var res = await f.Http.SendAsync(req); Check.Equal(HttpStatusCode.Unauthorized, res.StatusCode, "original Bearer precedence"); Check.Equal(0, f.Store.Touches, "no DML");
        });
        yield return ("ro_lookup_error_denies_sanitized_no_touch", async () => {
            await using var f = await Fixture.Start(captureLogs: true); var key = f.Store.Issue("alice"); f.Store.FailRead = true;
            using var res = await f.Send("/api/v1/agents/visual/sessions", key); Check.Equal(HttpStatusCode.Unauthorized, res.StatusCode, "SELECT unavailable is not stale allow");
            var body = await res.Content.ReadAsStringAsync(); Check.That(!body.Contains(key) && !body.Contains("SELECT"), "no secret/store diagnostics in body");
            Check.Equal(0, f.Store.Touches, "no error Touch");
        });
        yield return ("default_di_uses_original_sql_adapter_poison_guard", async () => {
            await using var f = await Fixture.Start(registerStore: false); f.ExpectedPoisonAttempts = 1;
            using var res = await f.Send("/api/v1/agents/visual/sessions", "synthetic-not-real-key");
            Check.Equal(HttpStatusCode.Unauthorized, res.StatusCode, "default DI does not bypass original data source");
            Check.Equal(1, f.Sql.Opens, "default adapter attempted original factory, whose poison prevents any real connection");
            Check.Equal(0, f.Store.Reads, "unregistered fake cannot be used implicitly");
        });
        yield return ("real_scheme_scope_caller_and_capture_remain_fail_closed", async () => {
            await using var f = await Fixture.Start(); f.Create("alice"); f.Create("bob", "project-B");
            var key = f.Store.Issue("alice", "a.specific.scope"); f.Config["Visual:Workspaces:project-B:Owners:0"] = "bob";
            var denied = await f.Snapshot(key, "project-B&owner=bob&ownerUserId=bob");
            Check.That(!denied.GetProperty("enabled").GetBoolean() && denied.GetProperty("runs").GetArrayLength() == 0, "credential owner not query owner");
            var own = await f.Snapshot(key); Check.Equal("alice", own.GetProperty("ownerUserId").GetString()!, "original authenticated owner");
            Check.That(!own.GetProperty("tabs")[0].GetProperty("capture").GetProperty("allowed").GetBoolean(), "read-only auth never grants capture");
            Check.Equal(0, f.Store.Touches, "scope denial also no Touch");
        });
        yield return ("real_scheme_sse_revalidates_readonly_no_touch", async () => {
            await using var f = await Fixture.Start(); f.Store.PoisonTouch = true; var key = f.Store.Issue("alice");
            await using var e = await f.Events(key); Check.That((await e.Next()).Data.GetProperty("enabled").GetBoolean(), "actual enabled SSE");
            await Check.Until(() => f.Store.Reads >= 2); f.Create(); Check.Equal("worker", (await e.Next()).Name, "healthy renewed validation keeps stream alive");
            Check.Equal(0, f.Store.Touches, "initial and live SELECT never Touch");
        });
        foreach (var change in new[] { "disable", "owner", "client", "scope-shrink", "scope-expand", "lookup-error" })
            yield return ("credential_live_revoke_" + change, async () => {
                await using var f = await Fixture.Start(captureLogs: true); var key = f.Store.Issue("alice");
                await using var e = await f.Events(key); await e.Next();
                if (change == "disable") f.Store.Disable(key);
                else if (change == "owner") f.Store.Change(key, c => c.OwnerUserId = "bob");
                else if (change == "client") f.Store.Change(key, c => c.ClientId = Guid.NewGuid().ToString("D"));
                else if (change == "scope-shrink") f.Store.Change(key, c => c.Scopes = "visual.read");
                else if (change == "scope-expand") f.Store.Change(key, c => c.Scopes = null);
                else f.Store.FailRead = true;
                await e.EndWithoutEntities(3500); Check.Equal(0, f.Store.Touches, "revocation rechecks are SELECT-only");
                Fixture.Evidence.Add(new { scenario = "credential_revocation", change, reads = f.Store.Reads, touches = f.Store.Touches, laterEntities = 0 });
            });
        yield return ("shared_key_two_workspace_streams_coalesce_live_select", async () => {
            await using var f = await Fixture.Start(); var key = f.Store.Issue("alice");
            await using var a = await f.Events(key); await a.Next(); await using var b = await f.Events(key, "project-B"); await b.Next();
            Check.Equal(2, f.Store.Reads, "two ORIGINAL per-request lookups, not authentication cache bypass");
            f.Store.BeforeRead = (n, ct) => n > 2 ? Task.Delay(100, ct) : Task.CompletedTask;
            await Check.Until(() => f.Store.Reads >= 3); await Task.Delay(180);
            Check.Equal(3, f.Store.Reads, "one shared subsequent validation, not two polls");
            f.Store.Disable(key); await Task.WhenAll(a.EndWithoutEntities(3500), b.EndWithoutEntities(3500));
            Check.Equal(0, f.Store.Touches, "coalescer cannot Touch");
            Fixture.Evidence.Add(new { scenario = "shared_key_validation", originalRequests = 2, firstRenewalLookups = 1, touches = f.Store.Touches });
        });
        yield return ("slow_revalidation_expires_without_stale_allow", async () => {
            await using var f = await Fixture.Start(); var key = f.Store.Issue("alice");
            await using var e = await f.Events(key); await e.Next();
            f.Store.BeforeRead = (n, ct) => n >= 2 ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask;
            await e.EndWithoutEntities(3500); Check.Equal(0, f.Store.Touches, "timeout no DML/stale identity");
        });
        foreach (var gate in new[] { "grant", "feature" })
            yield return ("real_handler_wave12_gate_revocation_" + gate, async () => {
                await using var f = await Fixture.Start(); var key = f.Store.Issue("alice");
                await using var e = await f.Events(key); await e.Next();
                if (gate == "grant") f.Config["Visual:Workspaces:project-A:Owners:0"] = "revoked";
                else f.Config["Visual:Enabled"] = "false";
                await e.EndWithoutEntities(); Check.Equal(0, f.Store.Touches, "Wave12 authority loss read-only");
            });
        yield return ("fresh_invalid_lookup_revokes_existing_stream_immediately_observed", async () => {
            await using var f = await Fixture.Start(); var key = f.Store.Issue("alice");
            await using var e = await f.Events(key); await e.Next(); f.Store.Disable(key);
            using var denied = await f.Send("/api/v1/agents/visual/health", key); Check.Equal(HttpStatusCode.Unauthorized, denied.StatusCode, "new original lookup sees disabled row");
            f.Create(); await e.EndWithoutEntities(); Check.Equal(0, f.Store.Touches, "no later pending IDs after observed rejection");
        });
        yield return ("display_name_change_does_not_create_false_permission_revoke", async () => {
            await using var f = await Fixture.Start(); var key = f.Store.Issue("alice");
            await using var e = await f.Events(key); await e.Next(); f.Store.Change(key, c => c.Name = "another synthetic display name");
            await Check.Until(() => f.Store.Reads >= 2); f.Create(); Check.Equal("worker", (await e.Next()).Name, "only authority fingerprint fields affect liveness");
            Check.Equal(0, f.Store.Touches, "still read-only");
        });
        // Pool/cache safety under simultaneous requests, same handler and fake stores.
        foreach (var scenario in ConcurrencyScenarios.All()) yield return scenario;
    }
}
