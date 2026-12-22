using System.Net;
using System.Text.Json;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.VisualMetadata.Tests;

internal static class Scenarios
{
    internal static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        foreach (var path in new[] { "sessions", "health", "events" })
            yield return ("anonymous_legacy_policy_cannot_authorize_visual_" + path, async () => {
                await using var f = await Fixture.Start(requireApiKey: false); f.Create("owl");
                using var req = Fixture.Request(path, owner: null); using var res = await f.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                Check.Equal(HttpStatusCode.Unauthorized, res.StatusCode, "visual requires authentication even when generic legacy policy is open");
                Check.Equal(0, f.ReadOnly.Reads.Count, "no manager resolution/read for anonymous");
            });
        foreach (var mode in new[] { "no-owner", "no-client", "empty-client", "duplicate-owner", "duplicate-client", "unauthenticated-claims" })
            yield return ("malformed_principal_fail_closed_" + mode, async () => {
                await using var f = await Fixture.Start(requireApiKey: false); f.Create(); f.Create("owl");
                using var req = Fixture.Request("sessions", identityMode: mode); using var res = await f.Http.SendAsync(req);
                Check.That(res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, "incomplete/ambiguous principal rejected");
                Check.Equal(0, f.ReadOnly.Reads.Count, "no fallback owner/owl metadata");
            });
        yield return ("idle_grant_revocation_closes_within_authority_tick", async () => {
            await using var f = await Fixture.Start(subscriptions: 1); f.Create();
            await using var events = await f.Events(); Check.That((await events.Next()).Data.GetProperty("enabled").GetBoolean(), "actual enabled feed");
            f.Config["Visual:Workspaces:project-A:Owners:0"] = "revoked";
            await events.EndWithoutEntities(); Disabled(await f.Snapshot());
            using var slot = f.Core.SubscribeScoped("alice", "project-A");
        });
        yield return ("feature_revocation_blocks_queued_invalidation", async () => {
            await using var f = await Fixture.Start(); await using var events = await f.Events(); await events.Next();
            f.Config["Visual:Enabled"] = "false"; f.Create();
            await events.EndWithoutEntities(); Disabled(await f.Snapshot());
        });
        yield return ("revocation_between_entities_cuts_current_batch", async () => {
            await using var f = await Fixture.Start(); await using var events = await f.Events(); await events.Next();
            f.AfterWrite = text => { if (text.StartsWith("event: worker\n", StringComparison.Ordinal))
                { f.AfterWrite = null; f.Config["Visual:Workspaces:project-A:Owners:0"] = "revoked"; } };
            f.Create(); Check.Equal("worker", (await events.Next()).Name, "one already-started event is drained");
            await events.EndWithoutEntities();
            Fixture.Evidence.Add(new { scenario = "per_event_revoke", beforeBoundary = "worker", laterEntities = 0 });
        });
        yield return ("onstarting_revocation_cannot_send_enabled_ready", async () => {
            await using var f = await Fixture.Start();
            f.Starting = _ => { f.Starting = null; f.Config["Visual:Enabled"] = "false"; };
            await using var events = await f.Events(); await events.EndWithoutEntities();
            Check.That(!events.Names.Contains("ready"), "no stale enabled ready after response-start revocation");
        });
        foreach (var mismatch in new[] { "schema", "owner", "workspace", "run-scope", "foreign-worker", "duplicate-run", "wrong-tab-hash", "foreign-tab", "future-version", "disabled-data", "foreign-active-tab" })
            yield return ("manager_scope_contract_mismatch_denied_" + mismatch, async () => {
                await using var f = await Fixture.Start(); f.Create(); var foreign = f.Create("bob");
                f.ReadOnly.Rewrite = s => mismatch switch {
                    "schema" => s with { Schema = "other/v9" }, "owner" => s with { OwnerUserId = "bob" },
                    "workspace" => s with { WorkspaceId = "project-B" },
                    "run-scope" => s with { Runs = f.Core.SnapshotScoped("bob", "project-A").Runs },
                    "foreign-worker" => s with { Workers = s.Workers.Concat(f.Core.SnapshotScoped("bob", "project-A").Workers).ToArray() },
                    "duplicate-run" => s with { Runs = [s.Runs[0], s.Runs[0]] },
                    "wrong-tab-hash" => s with { Tabs = [s.Tabs[0] with { TabId = new string('0', 24) }] },
                    "foreign-tab" => s with { Tabs = f.Core.SnapshotScoped("bob", "project-A").Tabs },
                    "future-version" => s with { Version = 0 }, "disabled-data" => s with { Enabled = false },
                    _ => s with { Windows = [s.Windows[0] with { ActiveTabId = f.Core.SnapshotScoped("bob", "project-A").Tabs[0].TabId }] } };
                var snapshot = await f.Snapshot(); Disabled(snapshot);
                Check.That(!snapshot.GetRawText().Contains(foreign.RunId.ToString("D")), "wrong manager scope never serialized");
            });
        foreach (var flag in new string?[] { null, "false", "invalid" })
            yield return ("default_flag_" + (flag ?? "absent"), async () => {
                await using var f = await Fixture.Start(flag); f.Create();
                var snapshot = await f.Snapshot(); Disabled(snapshot);
                await using var sse = await f.Events(); var ready = await sse.Next();
                Check.That(!ready.Data.GetProperty("enabled").GetBoolean(), "disabled ready");
                Check.Equal(0, f.ReadOnly.Subscriptions.Count, "no subscription allocated");
                Check.Equal(0, f.ReadOnly.Reads.Count, "no metadata polling/read under feature-off");
            });
        foreach (var absent in new[] { "manager", "grant", "core" })
            yield return ("missing_" + absent + "_disabled_without_capture", async () => {
                await using var f = await Fixture.Start(registerManager: absent != "manager", coreEnabled: absent != "core");
                if (absent == "grant") f.Config["Visual:Workspaces:project-A:Owners:0"] = "bob";
                Disabled(await f.Snapshot()); await using var sse = await f.Events(); Check.That(!(await sse.Next()).Data.GetProperty("enabled").GetBoolean(), "ready closed");
            });
        yield return ("four_owner_workspace_snapshots_and_events_are_partitioned", async () => {
            await using var f = await Fixture.Start();
            var scopes = new[] { ("alice", "project-A"), ("alice", "project-B"), ("bob", "project-A"), ("bob", "project-B") };
            var streams = new List<Sse>();
            try
            {
                foreach (var scope in scopes) { var e = await f.Events(scope.Item1, scope.Item2); streams.Add(e); var ready = await e.Next(); Check.That(ready.Data.GetProperty("enabled").GetBoolean(), "scope ready true"); }
                var commands = scopes.Select(s => f.Create(s.Item1, s.Item2)).ToArray();
                for (var i = 0; i < scopes.Length; i++)
                {
                    var scope = scopes[i]; var cmd = commands[i]; var snapshot = await f.Snapshot(scope.Item1, scope.Item2);
                    Check.Equal(scope.Item1, snapshot.GetProperty("ownerUserId").GetString()!, "authenticated envelope owner");
                    Check.Equal(scope.Item2, snapshot.GetProperty("workspaceId").GetString()!, "exact envelope workspace");
                    foreach (var name in new[] { "workers", "runs", "windows", "tabs" }) Check.Equal(1, snapshot.GetProperty(name).GetArrayLength(), "only own scoped tree");
                    Check.Equal(cmd.RunId, snapshot.GetProperty("runs")[0].GetProperty("runId").GetGuid(), "run matches exact owner/workspace");
                    long previous = 0;
                    foreach (var kind in new[] { "worker", "run", "window", "tab" })
                    {
                        var change = await streams[i].Next(); Check.Equal(kind, change.Name, "dependency order");
                        var version = change.Data.GetProperty("version").GetInt64(); Check.That(version > previous, "monotonic entity versions"); previous = version;
                        Check.Equal(2, change.Data.EnumerateObject().Count(), "invalidation only id/version");
                        var expected = kind switch { "worker" => cmd.WorkerId.ToString("N"), "run" => cmd.RunId.ToString("N"), "window" => cmd.WindowId.ToString("N"), _ => snapshot.GetProperty("tabs")[0].GetProperty("tabId").GetString()! };
                        Check.Equal(expected, change.Data.GetProperty(kind + "Id").GetString()!, "no foreign invalidation");
                    }
                }
            }
            finally { foreach (var stream in streams) await stream.DisposeAsync(); }
        });
        foreach (var selector in new[] { "project-C", "Project-A", "", "project-A&workspaceId=project-B", "project-A&WORKSPACEID=project-A", "..%2Fforeign", "project-A%3AOwners", "%20project-A" })
            yield return ("selector_no_fallback_" + selector, async () => {
                await using var f = await Fixture.Start(); f.Create(); f.Create(workspace: "project-B");
                Disabled(await f.Snapshot(workspace: selector));
                await using var e = await f.Events(workspace: selector); var ready = await e.Next(); Check.That(!ready.Data.GetProperty("enabled").GetBoolean(), "invalid selector disabled");
                Check.Equal(0, f.ReadOnly.Subscriptions.Count, "invalid selector no subscription");
            });
        yield return ("owner_query_header_body_never_choose_caller", async () => {
            await using var f = await Fixture.Start(); var own = f.Create(); f.Create("bob");
            using var req = Fixture.Request("sessions?workspaceId=project-A&owner=bob&ownerUserId=bob");
            req.Headers.Add("X-Owner-User-Id", "bob"); req.Headers.Add("X-Workspace-Id", "project-B"); req.Content = new StringContent("{\"ownerUserId\":\"bob\",\"workspaceId\":\"project-B\"}");
            using var response = await f.Http.SendAsync(req); using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check.Equal(own.RunId, json.RootElement.GetProperty("runs")[0].GetProperty("runId").GetGuid(), "caller and query workspace only");
        });
        yield return ("subscribe_before_ready_closes_bootstrap_race", async () => {
            await using var f = await Fixture.Start(); CreateVisualRun? command = null;
            f.Starting = _ => { f.Starting = null; command = f.Create(); };
            await using var e = await f.Events(); var ready = await e.Next();
            Check.Equal(0L, ready.Data.GetProperty("version").GetInt64(), "atomic subscription boundary precedes onstarting mutation");
            Check.Equal("worker", (await e.Next()).Name, "concurrent mutation not lost");
            var snapshot = await f.Snapshot(); Check.Equal(command!.RunId, snapshot.GetProperty("runs")[0].GetProperty("runId").GetGuid(), "snapshot contains concurrent run");
            Check.Equal(ready.Data.GetProperty("serverGeneration").GetGuid(), snapshot.GetProperty("serverGeneration").GetGuid(), "ready/snapshot same generation");
        });
        yield return ("reconnect_last_event_id_is_not_replay_snapshot_required", async () => {
            await using var f = await Fixture.Start(); var command = f.Create();
            await using (var old = await f.Events()) { await old.Next(); }
            f.Core.TransitionRun("alice", Guid.NewGuid(), command.RunId, VisualRunStatus.Open);
            await using var again = await f.Events(lastId: "foreign-generation:999999"); var ready = await again.Next();
            Check.Equal(8L, ready.Data.GetProperty("version").GetInt64(), "reconnect starts current boundary, not supplied cursor");
            var snapshot = await f.Snapshot(); Check.Equal("Open", snapshot.GetProperty("runs")[0].GetProperty("status").GetString()!, "fresh inventory includes missed change");
            Check.That(!ready.Data.GetRawText().Contains("foreign-generation"), "Last-Event-ID never reflected");
            f.Core.WorkerLost("alice", Guid.NewGuid(), command.RunId); Check.Equal("worker", (await again.Next()).Name, "later changes still subscribed");
        });
        yield return ("overflow_after_ready_emits_resync_not_partial_tree", async () => {
            await using var f = await Fixture.Start(eventCapacity: 4);
            f.AfterWrite = text => { if (text.StartsWith("event: ready\n")) { f.AfterWrite = null; f.Create(); f.Create(); } };
            await using var e = await f.Events(); await e.Next(); var resync = await e.Next();
            Check.Equal("resync", resync.Name, "overflow explicit"); Check.Equal("CURSOR_RESET", resync.Data.GetProperty("reason").GetString()!, "no silent loss");
            Check.Equal(2, (await f.Snapshot()).GetProperty("runs").GetArrayLength(), "resync repaired from full snapshot");
        });
        yield return ("overflow_before_reconnect_emits_snapshot_required", async () => {
            await using var f = await Fixture.Start(eventCapacity: 4); f.Create(); f.Create();
            await using var e = await f.Events(lastId: "0"); await e.Next(); var resync = await e.Next();
            Check.Equal("resync", resync.Name, "initial bounded history resync"); Check.Equal("SNAPSHOT_REQUIRED", resync.Data.GetProperty("reason").GetString()!, "bootstrap does not replay old events");
        });
        yield return ("core_cursor_reset_and_scope_gets_fail_closed", async () => {
            await using var f = await Fixture.Start(); var a = f.Create(); var b = f.Create("bob", "project-B");
            Check.Equal(404, f.Core.GetRunScoped("alice", "project-B", b.RunId).StatusCode, "foreign same-workspace deny");
            Check.Equal(404, f.Core.GetRunScoped("alice", "project-B", a.RunId).StatusCode, "cross workspace deny");
            foreach (var cursor in new long[] { -1, 999999 }) Check.That(f.Core.ChangesScoped("alice", "project-A", cursor).ResyncRequired, "invalid cursor resync");
            using var sub = f.Core.SubscribeScoped("alice", "project-A", 0, Guid.NewGuid()); Check.That(sub.Initial.ResyncRequired, "generation mismatch domain reset");
            Check.Equal(0, f.Core.SnapshotScoped("alice", "bad/selector").Runs.Count, "domain invalid selector empty");
        });
        yield return ("twofactor_requested_capture_never_permits_frames_or_mutations", async () => {
            await using var f = await Fixture.Start(); var c = f.Create(); f.Core.TransitionRun("alice", Guid.NewGuid(), c.RunId, VisualRunStatus.Open);
            f.Core.ObserveTab("alice", Guid.NewGuid(), new(c.RunId, c.BrowserEpoch, c.TargetId, c.BrowserContextId, c.LeaseId, c.Generation,
                VisualTabStatus.TwoFactor, "https://private.invalid/?secret=hidden", VisualReadiness.Ready, new(true, true), true));
            var snapshot = await f.Snapshot(); var tab = snapshot.GetProperty("tabs")[0];
            Check.Equal("AWAITING_2FA", snapshot.GetProperty("runs")[0].GetProperty("reasonCode").GetString()!, "2FA metadata reason");
            Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean(), "capture false even requested");
            Check.Equal("NONE", tab.GetProperty("capture").GetProperty("mode").GetString()!, "no mode");
            Check.Equal("DENIED_CAPTURE", tab.GetProperty("streamState").GetString()!, "no stream");
            foreach (var forbidden in new[] { "private.invalid", "secret", "leaseId", "token", "title", "cdp" }) Check.That(!snapshot.GetRawText().Contains(forbidden, StringComparison.OrdinalIgnoreCase), "allowlist/no authority leakage");
            foreach (var path in new[] { "ingest", "provision", "issue", "tokens", "revoke", "tabs/" + tab.GetProperty("tabId").GetString() + "/frames" })
            { using var req = Fixture.Request(path); using var res = await f.Http.SendAsync(req); Check.Equal(HttpStatusCode.NotFound, res.StatusCode, "metadata has no capture/issuer surface"); }
        });
        yield return ("positive_readiness_and_upstream_capture_bit_cannot_grant", async () => {
            await using var f = await Fixture.Start(); var c = f.Create();
            f.Core.TransitionRun("alice", Guid.NewGuid(), c.RunId, VisualRunStatus.Open);
            f.Core.ObserveTab("alice", Guid.NewGuid(), new(c.RunId, c.BrowserEpoch, c.TargetId, c.BrowserContextId, c.LeaseId, c.Generation,
                VisualTabStatus.Running, "dashboard", VisualReadiness.Ready, new(true, true), true));
            f.ReadOnly.Rewrite = s => s with { Tabs = s.Tabs.Select(t => t with { Capture = new(true, "LIVE", VisualReason.None), StreamState = "LIVE" }).ToArray() };
            var snapshot = await f.Snapshot(); var tab = snapshot.GetProperty("tabs")[0];
            Check.That(snapshot.GetProperty("enabled").GetBoolean() && tab.GetProperty("readiness").GetString() == "Ready", "positive metadata restrictions do not disable the test");
            Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean(), "API allowlist hard-denies upstream capture bit");
            Check.Equal("DENIED_CAPTURE", tab.GetProperty("streamState").GetString()!, "not a live permit");
            Check.Equal(1, snapshot.GetProperty("tabs").GetArrayLength(), "metadata remains visible to a client");
        });
        yield return ("rest_headers_and_repeat_get_are_readonly", async () => {
            await using var f = await Fixture.Start(); f.Create(); var before = await f.Snapshot();
            using var req = Fixture.Request("health?workspaceId=project-A"); using var response = await f.Http.SendAsync(req);
            Check.That(response.Headers.CacheControl?.NoStore == true && response.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff", "read-only privacy headers");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check.That(json.RootElement.GetProperty("readOnly").GetBoolean() && json.RootElement.GetProperty("metadataOnly").GetBoolean() &&
                !json.RootElement.GetProperty("framesEnabled").GetBoolean() && !json.RootElement.GetProperty("ingestEnabled").GetBoolean(), "health never grants transport");
            using var post = Fixture.Request("sessions?workspaceId=project-A"); post.Method = HttpMethod.Post;
            using var denied = await f.Http.SendAsync(post); Check.Equal(HttpStatusCode.MethodNotAllowed, denied.StatusCode, "no POST on read route");
            Check.Equal(before.GetRawText(), (await f.Snapshot()).GetRawText(), "reads/denied POST have no domain mutations");
        });
        yield return ("http_client_receives_metadata_and_revokes_inventory", ClientCompatibility);
        yield return ("http_client_reconnecting_to_new_generation_gets_fresh_inventory", ClientGenerationReset);
    }

    private static void Disabled(JsonElement root)
    {
        Check.That(!root.GetProperty("enabled").GetBoolean(), "disabled inventory");
        foreach (var key in new[] { "workers", "runs", "windows", "tabs" }) Check.Equal(0, root.GetProperty(key).GetArrayLength(), "disabled arrays empty");
    }
    private static async Task ClientCompatibility()
    {
        await using var f = await Fixture.Start();
        var command = f.Create();
        await using var events = await f.Events();
        Check.That((await events.Next()).Data.GetProperty("enabled").GetBoolean(), "metadata feed enabled");
        var snapshot = await f.Snapshot();
        var tab = snapshot.GetProperty("tabs").EnumerateArray().Single();
        Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean(), "no capture permit");
        Check.Equal("DENIED_CAPTURE", tab.GetProperty("streamState").GetString()!, "read-only stream state");
        Check.Equal(command.RunId, tab.GetProperty("runId").GetGuid(), "metadata uses the original run ID");
        f.Config["Visual:Enabled"] = "false";
        await events.EndWithoutEntities();
        Disabled(await f.Snapshot());
    }

    private static async Task ClientGenerationReset()
    {
        await using var first = await Fixture.Start();
        await using var next = await Fixture.Start();
        first.Create(); first.Create(); first.Create();
        var old = await first.Snapshot();
        var oldCursor = $"{old.GetProperty("serverGeneration").GetGuid()}:{old.GetProperty("version").GetInt64()}";
        var fresh = next.Create();
        await using var events = await next.Events(lastId: oldCursor);
        var ready = await events.Next();
        var snapshot = await next.Snapshot();
        var newGeneration = snapshot.GetProperty("serverGeneration").GetGuid();
        Check.Equal(newGeneration, ready.Data.GetProperty("serverGeneration").GetGuid(), "feed and snapshot agree on the new generation");
        Check.That(newGeneration != old.GetProperty("serverGeneration").GetGuid(), "generation changes across hosts");
        Check.That(snapshot.GetProperty("version").GetInt64() < old.GetProperty("version").GetInt64(), "revisions belong to their generation");
        Check.Equal(fresh.RunId, snapshot.GetProperty("runs").EnumerateArray().Single().GetProperty("runId").GetGuid(), "old inventory never replayed");
    }
}
