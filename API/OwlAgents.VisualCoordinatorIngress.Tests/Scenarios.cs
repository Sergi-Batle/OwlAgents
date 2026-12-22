using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OwlAgents.Api.Agents;
using OwlAgents.Core.Services.Visual;
using OwlAgents.VisualEndToEnd.Tests;

namespace OwlAgents.VisualCoordinatorIngress.Tests;

internal static class Scenarios
{
    internal static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        foreach (var env in new[] { "Production", "Development", "visualsocketsynthetic" })
            yield return ("environment_denied_" + env, async () => {
                await using var f = await Fixture.Start(environment: env);
                Missing(f.Ingress.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
                using var response = await f.Get("ingest?workspaceId=project-A"); Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "no route");
                Check.Equal(0, f.Broker.AuditSnapshot().Length, "no provisioning");
            });
        foreach (var option in new bool?[] { null, false })
            yield return ("coordinator_optin_" + (option?.ToString() ?? "absent"), async () => {
                await using var f = await Fixture.Start(fixtureOption: option);
                Missing(f.Ingress.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
                await Empty404(f, "ingest?workspaceId=project-A");
            });
        yield return ("route_optin_missing_instance_never_falls_back", async () => {
            await using var f = await Fixture.Start(registerIngress: false);
            var identity = new VisualSocketIdentity("alice", "project-A", Guid.NewGuid().ToString("D"), "legacy-epoch", "legacy-target");
            f.Broker.Provision(identity, TimeSpan.FromSeconds(30));
            // The legacy token contract exists but this explicit branch cannot use it without its owner.
            await Empty404(f, "ingest?workspaceId=project-A"); await f.UpgradeDenied("ingest?workspaceId=project-A");
            Check.That(!f.Broker.Counters(identity.RunId).ProducerAttached, "no fallback authentication");
        });
        yield return ("route_flag_off_cannot_provision_new_adapter", async () => {
            await using var f = await Fixture.Start(routeFlag: false);
            Missing(f.Ingress.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
            Check.Equal(0, f.Broker.AuditSnapshot().Length, "default lane untouched");
        });
        yield return ("host_auth_grants_no_adoption_and_secret_redaction", async () => {
            await using var f = await Fixture.Start();
            foreach (var caller in new[] { new Caller("alice", false), new Caller("alice", true, null), new Caller("mallory") })
                Missing(f.Ingress.ProvisionFixture(caller, Fixture.Command(), TimeSpan.FromSeconds(30), true));
            Missing(f.Ingress.ProvisionFixture(new Caller("alice"), Fixture.Command("project-C"), TimeSpan.FromSeconds(30), true));
            var c = Fixture.Command(); f.Core.CreateSyntheticRun("alice", Guid.NewGuid(), c);
            Missing(f.Ingress.ProvisionFixture(new Caller("alice"), c, TimeSpan.FromSeconds(30), true));
            Check.Equal(0, f.Broker.AuditSnapshot().Length, "existing metadata never adopted");
            var r = f.Provision();
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(r.Command.BrowserEpoch + ":" + r.Command.TargetId)))[..24];
            Check.Equal(hash, r.Lease.Correlation.TabId, "one canonical identity");
            var text = JsonSerializer.Serialize(r.Lease) + r.Lease + JsonSerializer.Serialize(f.Broker.AuditSnapshot()) + (await f.Snapshot()).GetRawText();
            Check.That(!text.Contains(r.Lease.Token), "secret absent from receipt/audit/REST");
        });
        foreach (var field in new[] { "token", "ownerUserId", "workspaceId", "runId", "leaseId", "generation", "browserEpoch", "targetId", "tabId", "browserContextId", "coreServerGeneration" })
            yield return ("hello_exact_binding_" + field, async () => {
                await using var f = await Fixture.Start(); var r = f.Provision();
                var changed = field == "generation" ? (object)2L : field is "runId" or "leaseId" or "coreServerGeneration" ? Guid.NewGuid().ToString("D") : "wrong";
                await using (var bad = await f.Ingest()) { await bad.Json(Change(r.Hello(), field, changed)); await bad.ClosedWithoutBinary(); }
                Check.Equal(VisualRunStatus.Opening, f.Core.GetRun("alice", r.Command.RunId).Value!.Status, "wrong hello does not consume valid token");
                await using var producer = await f.Producer(r);
                await using var replay = await f.Ingest(); await replay.Json(r.Hello()); await replay.ClosedWithoutBinary();
                Check.Equal(VisualRunStatus.Open, f.Core.GetRun("alice", r.Command.RunId).Value!.Status, "replay cannot disconnect winner");
            });
        yield return ("hello_duplicate_unknown_old_contract_and_scope_denied", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision();
            using var duplicate = JsonDocument.Parse(JsonSerializer.Serialize(r.Hello()).Replace("\"op\":\"hello\"", "\"op\":\"hello\",\"op\":\"hello\""));
            foreach (var hello in new object[] { Change(r.Hello(), "extra", true), duplicate.RootElement,
                new { op = "hello", token = r.Lease.Token, runId = r.Command.RunId, browserEpoch = r.Command.BrowserEpoch, targetId = r.Command.TargetId } })
            { await using var bad = await f.Ingest(); await bad.Json(hello); await bad.ClosedWithoutBinary(); }
            foreach (var scope in new[] { ("bob", "project-A"), ("alice", "project-B") })
            { await using var bad = await f.Ingest(scope.Item1, scope.Item2); await bad.Json(r.Hello()); await bad.ClosedWithoutBinary(); }
            await using var producer = await f.Producer(r);
        });
        yield return ("concurrent_real_hellos_one_winner", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision();
            var peers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => f.Ingest()));
            await Task.WhenAll(peers.Select(p => p.Json(r.Hello())));
            var accepted = 0;
            foreach (var peer in peers)
            {
                try { var message = await peer.Next(); if (message.Type == WebSocketMessageType.Text) { using var j = message.Json();
                    Check.Equal("accepted", j.RootElement.GetProperty("op").GetString()!, "only accepted response"); accepted++; }
                    else Check.Equal(WebSocketMessageType.Close, message.Type, "loser close"); }
                catch (System.Threading.Channels.ChannelClosedException) { }
            }
            Check.Equal(1, accepted, "one token winner across actual WS clients");
        });
        yield return ("cross_scope_unknown_frames_identical_empty_404_no_leaks", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r);
            var tab = r.Lease.Correlation.TabId;
            foreach (var test in new[] { ($"tabs/{tab}/frames?workspaceId=project-A", "bob"),
                ($"tabs/{tab}/frames?workspaceId=project-B", "alice"), ($"tabs/{new string('0', 24)}/frames?workspaceId=project-A", "alice"),
                ($"tabs/{tab}/frames?workspaceId=project-C", "alice"), ($"tabs/{tab}/frames?workspaceId=Project-A", "alice"),
                ($"tabs/{tab}/frames?workspaceId=project-A&workspaceId=project-B", "alice"),
                ($"tabs/{tab}/frames?workspaceId=project-A&owner=bob", "alice"),
                ("ingest?workspaceId=project-A&token=not-a-secret", "alice") })
            { await Empty404(f, test.Item1, test.Item2); await f.UpgradeDenied(test.Item1, test.Item2); }
            await Empty404(f, $"tabs/{tab}/frames?workspaceId=project-A", "alice", "https://fixture.invalid");
            using var unauthenticated = await f.Get($"tabs/{tab}/frames?workspaceId=project-A", owner: null);
            Check.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode, "loopback is not authentication");
            foreach (var (owner, workspace) in new[] { ("bob", "project-A"), ("alice", "project-B") })
                Check.Equal(0, (await f.Snapshot(owner, workspace)).GetProperty("runs").GetArrayLength(), "foreign REST scope empty");
            foreach (var mismatch in new[] { ("bob", "project-A", r.Command.RunId), ("alice", "project-B", r.Command.RunId), ("alice", "project-A", Guid.NewGuid()) })
                Missing(f.Ingress.Correlate(new Caller(mismatch.Item1), mismatch.Item2, mismatch.Item3, r.Command.BrowserEpoch, r.Command.TargetId, tab));
        });
        yield return ("two_runtime_producers_two_viewers_same_core_identity_isolated_pixels", async () => {
            await using var f = await Fixture.Start(); var a = f.Provision(); var b = f.Provision("bob", "project-B");
            await using var pa = await f.Producer(a); await using var pb = await f.Producer(b);
            await using var va = await f.Viewer(a); await using var vb = await f.Viewer(b);
            for (uint sequence = 1; sequence <= 3; sequence++)
                await Task.WhenAll(Transfer(pa, va, SyntheticJpeg.Colors[0], sequence), Transfer(pb, vb, SyntheticJpeg.Colors[1], sequence));
            Check.Equal(3L, f.Counters(a).Sent, "A three sends"); Check.Equal(3L, f.Counters(b).Sent, "B three sends");
            foreach (var r in new[] { a, b })
            {
                var snapshot = await f.Snapshot(r.Owner, r.Workspace);
                Check.Equal(r.Command.RunId.ToString("D"), snapshot.GetProperty("runs")[0].GetProperty("runId").GetString()!, "CORE/WS single run");
                var tab = snapshot.GetProperty("tabs")[0]; Check.Equal(r.Lease.Correlation.TabId, tab.GetProperty("tabId").GetString()!, "CORE/WS single tab");
                Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean(), "synthetic transport never grants CORE capture");
                Check.Equal("DENIED_CAPTURE", tab.GetProperty("streamState").GetString()!, "metadata remains denied");
                var correlation = f.Ingress.Correlate(new Caller(r.Owner), r.Workspace, r.Command.RunId, r.Command.BrowserEpoch, r.Command.TargetId, r.Lease.Correlation.TabId);
                Check.That(correlation.IsSuccess && correlation.Value!.SyntheticFixtureFramesAllowed && !correlation.Value.CoreCaptureAllowed, "separate authority receipt");
            }
        });
        yield return ("credits_no_demand_unsolicited_dropped_exactly_one_then_stop", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r);
            await p.Peer.NoMessage(); await using var v = await f.Viewer(r);
            await p.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 1));
            await Check.Until(() => f.Counters(r).Dropped == 1); await v.NoMessage(); await p.Peer.NoMessage();
            await Transfer(p, v, SyntheticJpeg.Colors[0], 2);
            await p.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 3));
            await Check.Until(() => f.Counters(r).Dropped == 2); await v.NoMessage();
            Check.Equal(1L, f.Counters(r).Accepted, "one producer credit"); Check.Equal(1L, f.Counters(r).Sent, "one viewer credit");
        });
        yield return ("two_viewers_one_run_bounded_fanout", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r);
            await using var a = await f.Viewer(r); await using var b = await f.Viewer(r);
            await a.Json(new { op = "want", n = 1 }); await b.Json(new { op = "want", n = 1 });
            await p.Peer.Control("want");
            // Both credits are observed before publication (no sleeps used to infer delivery).
            await Check.Until(() => f.AllViewersCredited(r, 2));
            var frame = SyntheticJpeg.Make(SyntheticJpeg.Colors[2], 1); await p.Frame(frame);
            await Pixel(a, frame, SyntheticJpeg.Colors[2], 1); await Pixel(b, frame, SyntheticJpeg.Colors[2], 1);
            Check.Equal(2L, f.Counters(r).Sent, "one frame two separately credited viewers");
        });
        foreach (var requested in new[] { false, true })
            yield return ("requested_" + requested + "_does_not_grant_capture", async () => {
                await using var f = await Fixture.Start(); var r = f.Provision(frames: false); await using var p = await f.Producer(r, requested: requested);
                await Empty404(f, "tabs/" + r.Lease.Correlation.TabId + "/frames?workspaceId=project-A");
                await p.Peer.NoMessage(); AssertCoreDenied(f, r);
            });
        yield return ("host_provision_default_has_no_frame_authority", async () => {
            await using var f = await Fixture.Start(); var c = Fixture.Command();
            var lease = f.Ingress.ProvisionFixture(new Caller("alice"), c, TimeSpan.FromSeconds(30));
            Check.Equal(200, lease.StatusCode, "metadata lease without frame opt-in"); var r = new Run(c, lease.Value!);
            await using var p = await f.Producer(r);
            await Empty404(f, "tabs/" + r.Lease.Correlation.TabId + "/frames?workspaceId=project-A"); AssertCoreDenied(f, r);
        });
        yield return ("explicit_host_synthetic_optin_requested_false_transports_only_fixture", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r, requested: false);
            await using var v = await f.Viewer(r); await Transfer(p, v, SyntheticJpeg.Colors[0], 1); AssertCoreDenied(f, r);
            using var health = await f.Get("health?workspaceId=project-A"); var text = await health.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(text); Check.That(!json.RootElement.GetProperty("framesEnabled").GetBoolean() &&
                !json.RootElement.GetProperty("ingestEnabled").GetBoolean(), "production metadata flags remain false");
        });
        foreach (var flag in new[] { "ready", "visible", "focused", "composited" })
            yield return ("restriction_" + flag + "_denies_viewer", async () => {
                await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r);
                await p.Json(Change(r.State(), flag, false));
                await p.Peer.Control("observed"); // real WS ACK, not a sleep used as a barrier
                await Empty404(f, "tabs/" + r.Lease.Correlation.TabId + "/frames?workspaceId=project-A");
                await p.Peer.NoMessage();
            });
        foreach (var field in new[] { "browserEpoch", "targetId", "leaseId", "generation", "browserContextId", "tabId" })
            yield return ("state_identity_mismatch_retires_" + field, async () => {
                await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r, heartbeat: false);
                await using var v = await f.Viewer(r);
                await p.Json(Change(r.State(), field, field == "generation" ? (object)2L : "mismatch"));
                await v.RevokedWithoutBinary(); await Check.Until(() => !f.Counters(r).ProducerAttached);
                Check.Equal(0, f.Core.SnapshotScoped(r.Owner, r.Workspace).Tabs.Count, "mismatched target never adopted");
            });
        foreach (var kind in new[] { "host", "grant", "core", "TwoFactor", "feature" })
            yield return ("pending_frame_revoked_before_new_send_" + kind, () => PendingRevocation(kind));
        yield return ("producer_crash_retires_core_sse_and_a_only_b_continues", async () => {
            await using var f = await Fixture.Start(); var a = f.Provision(); var b = f.Provision("bob", "project-B");
            await using var pa = await f.Producer(a); await using var pb = await f.Producer(b);
            await using var va = await f.Viewer(a); await using var vb = await f.Viewer(b);
            using var response = await f.Get("events?workspaceId=project-A");
            await using var sse = new SsePeer(response, await response.Content.ReadAsStreamAsync());
            Check.Equal("ready", (await sse.Next()).Event, "SSE ready before crash");
            await Task.WhenAll(Transfer(pa, va, SyntheticJpeg.Colors[0], 1), Transfer(pb, vb, SyntheticJpeg.Colors[1], 1));
            pa.Peer.Kill(); await va.RevokedWithoutBinary();
            await Check.Until(() => f.Core.GetRun(a.Owner, a.Command.RunId).Value?.Status == VisualRunStatus.Crashed);
            Check.Equal(VisualReason.WorkerGone, f.Core.GetRun(a.Owner, a.Command.RunId).Value!.Reason, "crash propagated to CORE");
            foreach (var name in new[] { "worker", "run", "window", "tab" }) Check.Equal(name, (await sse.Next()).Event, "crash SSE order");
            Check.Equal(0, (await f.Snapshot()).GetProperty("tabs").GetArrayLength(), "crash removes REST tab");
            await Transfer(pb, vb, SyntheticJpeg.Colors[1], 2);
            await using var replay = await f.Ingest(); await replay.Json(a.Hello()); await replay.ClosedWithoutBinary();
            Missing(f.Ingress.ProvisionFixture(new Caller(a.Owner), a.Command, TimeSpan.FromSeconds(30), true));
        });
        yield return ("heartbeat_timeout_real_without_scheduler", async () => {
            await using var f = await Fixture.Start(heartbeat: TimeSpan.FromMilliseconds(350)); var r = f.Provision();
            await using var p = await f.Producer(r, heartbeat: false); await using var v = await f.Viewer(r);
            await v.RevokedWithoutBinary(); await Check.Until(() => f.Core.GetRun(r.Owner, r.Command.RunId).Value!.Status == VisualRunStatus.Crashed);
            Check.That(!f.Counters(r).ProducerAttached, "timeout flushes transport");
        });
        yield return ("heartbeat_replay_rejected_no_lease_renewal", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r, heartbeat: false);
            await using var v = await f.Viewer(r);
            await p.Json(new { op = "heartbeat", sequence = 1 }); await p.Json(new { op = "heartbeat", sequence = 1 });
            await v.RevokedWithoutBinary(); Check.That(!f.Counters(r).ProducerAttached, "replayed heartbeat cannot revive");
        });
        yield return ("absolute_ttl_survives_heartbeats_and_expired_hello_denied", async () => {
            await using var f = await Fixture.Start(); var before = f.Provision(ttl: TimeSpan.FromMilliseconds(200));
            await Task.Delay(240); await using (var p = await f.Ingest()) { await p.Json(before.Hello()); await p.ClosedWithoutBinary(); }
            var r = f.Provision(ttl: TimeSpan.FromMilliseconds(650)); await using var producer = await f.Producer(r);
            await using var v = await f.Viewer(r); await Transfer(producer, v, SyntheticJpeg.Colors[0], 1);
            await v.RevokedWithoutBinary(); await Check.Until(() => !f.Counters(r).ProducerAttached);
            Check.That(DateTimeOffset.UtcNow >= r.Lease.ExpiresAt, "absolute expiry despite live heartbeats");
        });
        yield return ("host_dispose_old_identity_not_adopted_by_new_host", async () => {
            Run old;
            await using (var f = await Fixture.Start()) { old = f.Provision(); await using var p = await f.Producer(old);
                await using var v = await f.Viewer(old); await Transfer(p, v, SyntheticJpeg.Colors[0], 1);
                f.Ingress.Dispose(); await v.RevokedWithoutBinary(); }
            await using var next = await Fixture.Start();
            await using (var denied = await next.Ingest()) { await denied.Json(old.Hello()); await denied.ClosedWithoutBinary(); }
            Check.Equal(0, (await next.Snapshot()).GetProperty("runs").GetArrayLength(), "no adoption from network hello");
            var fresh = next.Provision(); await using var producer = await next.Producer(fresh); await using var viewer = await next.Viewer(fresh);
            await Transfer(producer, viewer, SyntheticJpeg.Colors[1], 1);
        });
        yield return ("unconsumed_token_revoked_before_real_hello", async () => {
            await using var f = await Fixture.Start(); var r = f.Provision();
            Check.That(f.Ingress.RevokeFixture(new Caller(r.Owner), r.Workspace, r.Command.RunId), "host revokes unconsumed token");
            await using var denied = await f.Ingest(); await denied.Json(r.Hello()); await denied.ClosedWithoutBinary();
            Check.That(!f.Counters(r).ProducerAttached && f.Counters(r).Sent == 0, "old credential cannot revive reserved slot");
        });
        foreach (var state in new[] { "Unknown", "0", "running" })
            yield return ("unknown_state_fail_closed_" + state, async () => {
                await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r, heartbeat: false);
                await using var v = await f.Viewer(r); await p.Json(r.State(status: state)); await v.RevokedWithoutBinary();
                Check.That(!f.Counters(r).ProducerAttached && f.Counters(r).Sent == 0, "invalid state never grants or leaks");
            });
        yield return ("expired_fixture_heartbeat_cannot_revive_old_identity", async () => {
            await using var f = await Fixture.Start(heartbeat: TimeSpan.FromMilliseconds(350));
            var a = f.Provision(); var b = f.Provision("bob", "project-B");
            await using var pa = await f.Producer(a, heartbeat: false); await using var pb = await f.Producer(b);
            await using var va = await f.Viewer(a); await using var vb = await f.Viewer(b);
            await va.RevokedWithoutBinary(); await Transfer(pb, vb, SyntheticJpeg.Colors[1], 1);
            await using var denied = await f.Ingest(); await denied.Json(a.Hello()); await denied.ClosedWithoutBinary();
            Check.Equal(0L, f.Counters(a).Sent, "expired A cannot leak B pixels");
        });
        yield return ("send_gate_core_recheck_without_sweep_deterministic", SendGateWithoutSweep);
    }

    private static async Task PendingRevocation(string kind)
    {
        await using var f = await Fixture.Start(); var a = f.Provision(); var b = f.Provision("bob", "project-B");
        await using var pa = await f.Producer(a); await using var pb = await f.Producer(b);
        await using var va = await f.Viewer(a); await using var vb = await f.Viewer(b);
        await va.Json(new { op = "config", maxWidth = 32, maxHeight = 24, maxFps = 1 });
        await Transfer(pa, va, SyntheticJpeg.Colors[0], 1);
        await va.Json(new { op = "want", n = 1 }); await pa.Peer.Control("want");
        await pa.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 2));
        await Check.Until(() => f.Counters(a).Accepted == 2);
        Check.Equal(1L, f.Counters(a).Sent, "frame two is pending behind pacing BEFORE revocation");
        if (kind == "host") Check.That(f.Ingress.RevokeFixture(new Caller(a.Owner), a.Workspace, a.Command.RunId), "host revocation");
        else if (kind == "grant") f.Configuration["Visual:Workspaces:project-A:Owners:0"] = "revoked";
        else if (kind == "core") f.Core.WorkerLost(a.Owner, Guid.NewGuid(), a.Command.RunId);
        else if (kind == "feature") f.Configuration["Visual:SyntheticCoordinatorIngressEnabled"] = "false";
        else await pa.Json(a.State(status: "TwoFactor"));
        await va.RevokedWithoutBinary();
        await Check.Until(() => !f.Counters(a).ProducerAttached);
        Check.Equal(1L, f.Counters(a).Sent, "no pending/new binary after revoke point");
        Check.That(!f.Counters(a).CaptureDemand, "credit flushed");
        if (kind == "feature") { f.Configuration["Visual:SyntheticCoordinatorIngressEnabled"] = "true"; }
        if (kind == "grant") f.Configuration["Visual:Workspaces:project-A:Owners:0"] = "alice";
        // Feature disable intentionally revokes all producers. Other run-scoped failures do not.
        if (kind != "feature") await Transfer(pb, vb, SyntheticJpeg.Colors[1], 1);
        await using var replay = await f.Ingest(); await replay.Json(a.Hello()); await replay.ClosedWithoutBinary();
        Check.Equal(1L, f.Counters(a).Sent, "regrant/replay cannot resurrect old capacity");
    }

    private static async Task Transfer(Producer p, SocketPeer v, uint color, uint sequence)
    {
        await v.Json(new { op = "want", n = 1 }); await p.Peer.Control("want");
        var frame = SyntheticJpeg.Make(color, sequence); await p.Frame(frame); await Pixel(v, frame, color, sequence);
        await p.Peer.Control("stop"); // drain speculative want/stop; never confuse old producer credit with new credit
    }
    private static async Task Pixel(SocketPeer v, byte[] expected, uint color, uint sequence)
    {
        var message = await v.Next(); Check.Equal(WebSocketMessageType.Binary, message.Type, "actual viewer binary");
        Check.That(expected.SequenceEqual(message.Bytes), "wire byte exact"); SyntheticJpeg.Validate(message.Bytes, color, sequence);
    }
    private static object Change(object value, string field, object changed)
    {
        var map = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(value))!;
        map[field] = JsonSerializer.SerializeToElement(changed); return map;
    }
    private static void Missing<T>(VisualSyntheticResult<T> result) where T : class
    { Check.Equal(404, result.StatusCode, "private denial"); Check.That(result.Value is null, "empty denial"); }
    private static void AssertCoreDenied(Fixture f, Run r)
    {
        var tab = f.Core.GetTabScoped(r.Owner, r.Workspace, r.Lease.Correlation.TabId).Value!;
        Check.That(!tab.Capture.Allowed && tab.Capture.Mode == "NONE" && tab.StreamState == "DENIED_CAPTURE", "CORE capture authority unchanged");
    }
    private static async Task Empty404(Fixture f, string path, string owner = "alice", string? origin = null)
    {
        using var response = await f.Get(path, owner, origin);
        Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "indistinguishable 404");
        Check.Equal(0, (await response.Content.ReadAsByteArrayAsync()).Length, "no leak body");
        Check.That(response.Headers.CacheControl?.NoStore == true && response.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff", "no-store and nosniff");
    }

    // Narrow deterministic cut-point test, complementing actual LIVE pending-frame tests above.
    // Reflection observes existing internal broker handles; no test hook/endpoint in shipped authority.
    private static async Task SendGateWithoutSweep()
    {
        await using var f = await Fixture.Start(); var r = f.Provision(); await using var p = await f.Producer(r);
        object? Call(string method, params object[] args) => typeof(SyntheticVisualSocketBroker).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(f.Broker, args);
        var viewer = Call("Attach", r.Owner, r.Workspace, r.Lease.Correlation.TabId)!;
        using var want = JsonSerializer.SerializeToDocument(new { op = "want", n = 1 });
        Check.That((bool)Call("Control", viewer, want.RootElement)!, "unit viewer credit");
        await p.Peer.Control("want"); await p.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 1));
        await Check.Until(() => f.Counters(r).Accepted == 1);
        // Hold ingress gate to prevent periodic producer liveness from winning this particular race.
        var gate = typeof(VisualSyntheticCoordinatorIngress).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Ingress)!;
        using var recorder = new SendRecorder();
        lock (gate)
        {
            f.Core.WorkerLost(r.Owner, Guid.NewGuid(), r.Command.RunId);
            var task = Call("SendPending", viewer, recorder, (Func<bool>)(() => true), CancellationToken.None);
            Check.That(task is null, "send gate denies pending frame after external CORE revoke WITHOUT Sweep");
            Check.Equal(0, recorder.Sends, "no SendAsync initiated");
            Check.Equal(0L, f.Counters(r).Sent, "not counted as sent");
            Check.That(!f.Counters(r).ProducerAttached, "transport retired in same send gate");
        }
        Call("Detach", viewer);
    }
}

internal sealed class SendRecorder : WebSocket
{
    internal int Sends;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
    public override void Dispose() { }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken ct) => throw new NotSupportedException();
    public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType type, bool end, CancellationToken ct)
    { Sends++; return Task.CompletedTask; }
}
