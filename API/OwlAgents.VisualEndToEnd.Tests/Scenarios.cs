using System.Net;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.VisualEndToEnd.Tests;

[SupportedOSPlatform("windows")]
internal static class Scenarios
{
    internal static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        yield return ("defaults_disabled_no_provisioning", Defaults);
        foreach (var environment in new[] { "Production", "Development" })
            yield return ($"no_socket_routes_in_{environment}", () => MappingGate(environment, true));
        yield return ("synthetic_flag_false_has_no_socket_routes", () => MappingGate(VisualSocketEndpoints.SyntheticEnvironment, false));
        yield return ("disabled_broker_rejects_mapped_socket_routes", BrokerDisabled);
        yield return ("feature_revocation_blocks_both_lanes", FeatureGate);
        yield return ("exact_route_surface_no_product_mutations", RouteSurface);
        yield return ("real_policy_rejects_anonymous_and_bad_caller", Authentication);
        yield return ("four_scopes_simultaneous_real_jpeg_rest_sse_two_lanes", FourScopes);
        yield return ("foreign_owner_workspace_unknown_and_selectors_are_404", Isolation);
        yield return ("token_invalid_identity_then_valid_consumed_once", TokenAuthority);
        yield return ("token_concurrent_hello_has_one_winner", TokenRace);
        yield return ("expired_token_rejected_before_hello", ExpiredHello);
        yield return ("active_ttl_closes_producer_and_viewer", ActiveTtl);
        yield return ("real_jpeg_zero_credit_zero_delivery_then_one_credit", Credit);
        yield return ("real_wall_clock_ws_text_stale_and_recovery", Stale);
        yield return ("producer_kill_A_B_continues_new_identity_reconnect", KillReconnect);
        yield return ("last_viewer_detach_stop_and_viewer_reconnect", ViewerReconnect);
        yield return ("capture_revoked_no_later_binary_B_unaffected", CaptureRevoked);
        yield return ("grant_revoked_no_frames_no_sse_entity_rest_disabled", GrantRevoked);
        yield return ("metadata_capture_gate_cannot_authorize_socket", MetadataGate);
        yield return ("metadata_ungranted_and_owner_spoof_fail_closed", MetadataScope);
        yield return ("privacy_twofactor_stops_A_B_stays_live", TwoFactor);
        foreach (var flag in new[] { "Visual:Enabled", "Visual:SyntheticSocketsEnabled" })
            yield return ($"active_flag_revoked_{flag}", () => FlagRevoked(flag));
        yield return ("sse_reconnect_bootstrap_snapshot_no_duplicate_entities", SseReconnect);
        yield return ("fixture_host_stop_new_host_reconnect_no_adoption", HostReconnect);
        yield return ("fixture_shutdown_releases_active_connections", Shutdown);
    }
    private static Task Defaults()
    {
        var broker = new SyntheticVisualSocketBroker();
        Check.That(!broker.Enabled, "default broker disabled");
        try { broker.Provision(LoopbackFixture.Identity(), TimeSpan.FromMinutes(1)); throw new Exception("disabled provisioning accepted"); }
        catch (InvalidOperationException) { }
        Check.That(!new VisualSessionOptions().EnableSyntheticMetadata && !new VisualCapture().Allowed, "CORE defaults remain NO_GO");
        return Task.CompletedTask;
    }
    private static async Task MappingGate(string environment, bool flag)
    {
        await using var f = await LoopbackFixture.Start(environment, flag);
        var routes = Routes(f);
        Check.Equal(3, routes.Length, "only metadata routes mapped");
        foreach (var path in new[] { "ingest", "tabs/012345678901234567890123/frames" })
        {
            using var response = await f.Request(path);
            Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "socket route absent");
        }
    }
    private static async Task BrokerDisabled()
    {
        await using var f = await LoopbackFixture.Start(brokerEnabled: false);
        Check.Equal(5, Routes(f).Length, "explicit mapping alone not authority");
        using var response = await f.Request("ingest?workspaceId=project-A");
        Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "disabled broker missing");
    }
    private static async Task FeatureGate()
    {
        await using var f = await LoopbackFixture.Start(metadataEnabled: false);
        f.CreateMetadata("alice", "project-A");
        using var snapshot = await f.Snapshot("alice", "project-A");
        Check.That(!snapshot.RootElement.GetProperty("enabled").GetBoolean(), "metadata flag closed");
        Check.Equal(0, snapshot.RootElement.GetProperty("tabs").GetArrayLength(), "disabled metadata empty");
        using var response = await f.Request("ingest?workspaceId=project-A");
        Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "socket feature gate closed");
    }
    private static string[] Routes(LoopbackFixture f) => f.App.Services.GetRequiredService<EndpointDataSource>().Endpoints
        .Cast<RouteEndpoint>().Select(e => e.RoutePattern.RawText!).Order().ToArray();
    private static async Task RouteSurface()
    {
        await using var f = await LoopbackFixture.Start();
        var expected = new[] { "events", "health", "ingest", "sessions", "tabs/{tabId}/frames" }
            .Select(p => "/api/v1/agents/visual/" + p).Order().ToArray();
        Check.That(expected.SequenceEqual(Routes(f)), "exactly five explicitly mapped synthetic routes");
        foreach (var endpoint in f.App.Services.GetRequiredService<EndpointDataSource>().Endpoints)
            Check.That(endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>().Any(a => a.Policy == "AgentApi"), "all routes require real policy");
        foreach (var path in new[] { "tokens", "provision", "runs/run/replay", "runs/run/terminate-worker", "runs/run/close-browser", "tabs/tab/activate", "tabs/tab/pause", "tabs/tab/resume", "tabs/tab/refresh" })
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
        {
            using var response = await f.Request(path, method: method);
            Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "no mutation/provision route");
        }
    }
    private static async Task Authentication()
    {
        await using var f = await LoopbackFixture.Start();
        foreach (var caller in new string?[] { null, "invalid-synthetic" })
        foreach (var path in new[] { "sessions", "events", "health", "ingest?workspaceId=project-A" })
        {
            using var response = await f.Request(path, caller);
            Check.Equal(HttpStatusCode.Unauthorized, response.StatusCode, "real policy requires synthetic key");
        }
    }
    private static async Task Transfer(SocketPeer producer, SocketPeer viewer, uint color, uint seq)
    {
        await viewer.Json(new { op = "want", n = 1 });
        using (var want = (await producer.Control("want")).Json()) Check.Equal(1, want.RootElement.GetProperty("n").GetInt32(), "one producer credit");
        var frame = SyntheticJpeg.Make(color, seq);
        await producer.Frame(frame);
        var received = await viewer.Next();
        Check.Equal(WebSocketMessageType.Binary, received.Type, "frame WS binary");
        Check.That(frame.SequenceEqual(received.Bytes), "wire byte-exact over actual loopback");
        SyntheticJpeg.Validate(received.Bytes, color, seq);
        // Receive the explicit stop barrier before another want. A speculative producer want
        // can precede the final viewer send; reusing that old control would race server credit.
        await producer.Control("stop");
    }
    private static async Task FourScopes()
    {
        await using var f = await LoopbackFixture.Start();
        var scopes = new[] { ("alice", "project-A"), ("alice", "project-B"), ("bob", "project-A"), ("bob", "project-B") };
        var streams = new List<SsePeer>();
        var sockets = new List<(VisualSocketIdentity Id, SocketPeer Producer, SocketPeer Viewer)>();
        foreach (var (owner, workspace) in scopes)
        {
            var sse = await f.Events(owner, workspace);
            var ready = await sse.Next();
            Check.Equal("ready", ready.Event, "ready before any metadata mutation");
            Check.That(ready.Data.GetProperty("enabled").GetBoolean() && !ready.Data.GetProperty("capture").GetProperty("allowed").GetBoolean(), "SSE metadata-only enabled");
            Check.Equal(workspace, ready.Data.GetProperty("workspaceId").GetString()!, "SSE exact workspace");
            streams.Add(sse);
            var run = await f.Ready(owner, workspace);
            sockets.Add((run.Id, run.Producer, run.Viewer));
        }
        var metadata = scopes.Select(s => f.CreateMetadata(s.Item1, s.Item2)).ToArray();
        await Task.WhenAll(sockets.Select((s, i) => Transfer(s.Producer, s.Viewer, SyntheticJpeg.Colors[i], (uint)(11 + i * 20))));
        for (var i = 0; i < scopes.Length; i++)
        {
            var ids = new[] { metadata[i].WorkerId.ToString("N"), metadata[i].RunId.ToString("N"), metadata[i].WindowId.ToString("N"),
                f.Manager.SnapshotScoped(scopes[i].Item1, scopes[i].Item2).Tabs.Single().TabId };
            var kinds = new[] { "worker", "run", "window", "tab" };
            long version = 0;
            for (var n = 0; n < 4; n++)
            {
                var change = await streams[i].Next();
                Check.Equal(kinds[n], change.Event, "scope SSE order");
                Check.Equal(ids[n], change.Data.GetProperty(kinds[n] + "Id").GetString()!, "only own scope event IDs");
                Check.That(change.Data.GetProperty("version").GetInt64() > version, "SSE version monotone");
                version = change.Data.GetProperty("version").GetInt64();
            }
            using var snapshot = await f.Snapshot(scopes[i].Item1, scopes[i].Item2);
            var root = snapshot.RootElement;
            foreach (var name in new[] { "workers", "runs", "windows", "tabs" }) Check.Equal(1, root.GetProperty(name).GetArrayLength(), "scope REST collection single");
            Check.Equal(metadata[i].RunId, root.GetProperty("runs")[0].GetProperty("runId").GetGuid(), "REST matches CORE SSE, not socket lane");
            Check.That(!root.GetRawText().Contains(sockets[i].Id.RunId, StringComparison.Ordinal), "ingest does NOT invent CORE metadata");
            Check.Equal("DENIED_CAPTURE", root.GetProperty("tabs")[0].GetProperty("streamState").GetString()!, "CORE remains capture denied while socket lane sends");
            Check.That(!root.GetProperty("tabs")[0].GetProperty("capture").GetProperty("allowed").GetBoolean(), "no capture bypass");
            using var health = await f.Request("health?workspaceId=" + scopes[i].Item2, scopes[i].Item1);
            using var json = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
            Check.That(!json.RootElement.GetProperty("framesEnabled").GetBoolean() && !json.RootElement.GetProperty("ingestEnabled").GetBoolean(), "metadata health honestly does not claim socket integration");
        }
        Check.Equal(4, sockets.Select(s => s.Id.TabId).Distinct().Count(), "four distinct synthetic pixel identities");
    }
    private static async Task Isolation()
    {
        await using var f = await LoopbackFixture.Start();
        var run = await f.Ready();
        var unknown = LoopbackFixture.Identity();
        var paths = new[] { LoopbackFixture.ViewerPath(run.Id), LoopbackFixture.ViewerPath(run.Id).Replace("project-A", "project-B"),
            LoopbackFixture.ViewerPath(unknown), LoopbackFixture.ViewerPath(run.Id) + "&ownerUserId=alice",
            LoopbackFixture.ViewerPath(run.Id) + "&workspaceId=project-A",
            LoopbackFixture.ViewerPath(run.Id).Replace("project-A", "PROJECT-A"),
            LoopbackFixture.ViewerPath(run.Id).Replace("project-A", "project-C") };
        foreach (var (path, owner) in paths.Select((p, i) => (p, i == 0 ? "bob" : "alice")))
        {
            using var response = await f.Request(path, owner);
            Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "foreign/malformed indistinguishable 404");
            Check.That(response.Headers.CacheControl?.NoStore == true, "404 no-store");
            Check.Equal("", await response.Content.ReadAsStringAsync(), "404 empty no inventory");
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/v1/agents/visual/" + LoopbackFixture.ViewerPath(run.Id));
        request.Headers.Authorization = new("Bearer", "alice"); request.Headers.Add("Origin", "http://fixture.invalid");
        using var origin = await f.Http.SendAsync(request);
        Check.Equal(HttpStatusCode.NotFound, origin.StatusCode, "browser Origin denied");
        await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 7);
    }
    private static async Task TokenAuthority()
    {
        await using var f = await LoopbackFixture.Start();
        var id = LoopbackFixture.Identity(); var token = f.Token(id);
        var invalid = await f.Hello(id, new string('0', 64)); await invalid.ClosedWithoutBinary();
        var foreignOwner = await f.Hello(id, token, "bob"); await foreignOwner.ClosedWithoutBinary();
        var foreignWorkspace = await f.Hello(id, token, workspace: "project-B"); await foreignWorkspace.ClosedWithoutBinary();
        var wrongEpoch = await f.Hello(id with { BrowserEpoch = "different-epoch" }, token); await wrongEpoch.ClosedWithoutBinary();
        var valid = await f.Hello(id, token);
        await valid.Json(new { op = "journal", code = "FIXTURE_READY" });
        await Check.Until(() => f.Broker.AuditSnapshot().Any(a => a.Code == "FIXTURE_READY"));
        var reused = await f.Hello(id, token); await reused.ClosedWithoutBinary();
        Check.Equal(1, f.Broker.AuditSnapshot().Count(a => a.Code == "HELLO_ACCEPTED"), "one valid authentication only");
        Check.Equal(5, f.Broker.AuditSnapshot().Count(a => a.Code == "HELLO_DENIED"), "every invalid identity/reuse rejected by real hello handler");
        Check.That(!JsonSerializer.Serialize(f.Broker.AuditSnapshot()).Contains(token, StringComparison.Ordinal), "audit no token");
    }
    private static async Task TokenRace()
    {
        await using var f = await LoopbackFixture.Start();
        var id = LoopbackFixture.Identity(); var token = f.Token(id);
        var peers = await Task.WhenAll(f.Hello(id, token), f.Hello(id, token));
        await Check.Until(() => f.Broker.AuditSnapshot().Count(a => a.Code is "HELLO_ACCEPTED" or "HELLO_DENIED") == 2);
        Check.Equal(1, f.Broker.AuditSnapshot().Count(a => a.Code == "HELLO_ACCEPTED"), "atomic one-use winner");
        Check.Equal(1, f.Broker.AuditSnapshot().Count(a => a.Code == "HELLO_DENIED"), "atomic one-use loser");
        Check.That(f.Broker.Counters(id.RunId).ProducerAttached, "winning producer still attached");
        GC.KeepAlive(peers);
    }
    private static async Task ExpiredHello()
    {
        await using var f = await LoopbackFixture.Start();
        var id = LoopbackFixture.Identity(); var token = f.Token(id, TimeSpan.FromMilliseconds(100));
        await Task.Delay(180);
        var peer = await f.Hello(id, token); await peer.ClosedWithoutBinary();
        Check.That(!f.Broker.AuditSnapshot().Any(a => a.Code == "HELLO_ACCEPTED"), "expired token never authenticates");
    }
    private static async Task ActiveTtl()
    {
        await using var f = await LoopbackFixture.Start();
        var run = await f.Ready(ttl: TimeSpan.FromSeconds(2));
        await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 1);
        await run.Viewer.ClosedWithoutBinary(); await run.Producer.ClosedWithoutBinary();
        await Check.Until(() => !f.Broker.Counters(run.Id.RunId).ProducerAttached && f.Broker.Counters(run.Id.RunId).Viewers == 0);
        using var response = await f.Request(LoopbackFixture.ViewerPath(run.Id));
        Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "expired active identity cannot reconnect");
    }
    private static async Task Credit()
    {
        await using var f = await LoopbackFixture.Start(); var run = await f.Ready();
        await run.Producer.NoMessage(); // permission alone is not capture demand
        await run.Producer.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 1));
        await Check.Until(() => f.Broker.Counters(run.Id.RunId).Dropped == 1);
        await run.Viewer.NoMessage();
        await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 2);
        await run.Producer.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 3));
        await Check.Until(() => f.Broker.Counters(run.Id.RunId).Dropped >= 2);
        await run.Viewer.NoMessage();
        Check.Equal(1L, f.Broker.Counters(run.Id.RunId).Sent, "one credit exactly one sent");
    }
    private static async Task Stale()
    {
        await using var f = await LoopbackFixture.Start(); var run = await f.Ready();
        var started = System.Diagnostics.Stopwatch.StartNew();
        await run.Viewer.Json(new { op = "want", n = 1 }); await run.Producer.Control("want");
        var control = await run.Viewer.Next(5000);
        Check.Equal(WebSocketMessageType.Text, control.Type, "STALE is real WS text, not binary JSON");
        using var json = control.Json();
        Check.Equal("state", json.RootElement.GetProperty("op").GetString()!, "state op");
        Check.Equal("STALE", json.RootElement.GetProperty("streamState").GetString()!, "stale state");
        Check.Equal("NO_FRAMES_3S", json.RootElement.GetProperty("reason").GetString()!, "stale reason");
        Check.That(started.Elapsed >= TimeSpan.FromMilliseconds(2900), "real wall clock, no fake advancement");
        await run.Producer.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 1));
        var frame = await run.Viewer.Next(); Check.Equal(WebSocketMessageType.Binary, frame.Type, "recovered frame");
        SyntheticJpeg.Validate(frame.Bytes, SyntheticJpeg.Colors[0], 1);
    }
    private static async Task KillReconnect()
    {
        await using var f = await LoopbackFixture.Start(); var a = await f.Ready(); var b = await f.Ready("bob", "project-B");
        await Task.WhenAll(Transfer(a.Producer, a.Viewer, SyntheticJpeg.Colors[0], 1), Transfer(b.Producer, b.Viewer, SyntheticJpeg.Colors[1], 50));
        a.Producer.Kill(); await a.Viewer.ClosedWithoutBinary();
        await Check.Until(() => !f.Broker.Counters(a.Id.RunId).ProducerAttached);
        await Transfer(b.Producer, b.Viewer, SyntheticJpeg.Colors[1], 51);
        var replay = await f.Hello(a.Id, a.Token); await replay.ClosedWithoutBinary();
        using var missing = await f.Request(LoopbackFixture.ViewerPath(a.Id));
        Check.Equal(HttpStatusCode.NotFound, missing.StatusCode, "dead producer tab missing");
        var replacement = await f.Ready();
        Check.That(replacement.Id.BrowserEpoch != a.Id.BrowserEpoch && replacement.Id.TabId != a.Id.TabId, "new identity no adoption");
        await Task.WhenAll(Transfer(replacement.Producer, replacement.Viewer, SyntheticJpeg.Colors[2], 1), Transfer(b.Producer, b.Viewer, SyntheticJpeg.Colors[1], 52));
    }
    private static async Task ViewerReconnect()
    {
        await using var f = await LoopbackFixture.Start(); var run = await f.Ready();
        await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 1);
        await run.Viewer.Json(new { op = "want", n = 1 });
        await run.Producer.Control("want");
        run.Viewer.Kill();
        await Check.Until(() => f.Broker.Counters(run.Id.RunId).Viewers == 0);
        await run.Producer.Control("stop");
        Check.That(f.Broker.Counters(run.Id.RunId).ProducerAttached, "close view does not kill producer");
        var viewer = await f.Connect(LoopbackFixture.ViewerPath(run.Id));
        await Transfer(run.Producer, viewer, SyntheticJpeg.Colors[0], 2);
    }
    private static async Task CaptureRevoked()
    {
        await using var f = await LoopbackFixture.Start(); var a = await f.Ready(); var b = await f.Ready("bob", "project-B");
        await Task.WhenAll(Transfer(a.Producer, a.Viewer, SyntheticJpeg.Colors[0], 1), Transfer(b.Producer, b.Viewer, SyntheticJpeg.Colors[1], 1));
        // No pre-revocation frame is in flight: first binary fully received and credit exhausted.
        await a.Viewer.Json(new { op = "want", n = 1 }); await a.Producer.Control("want");
        f.Broker.SetPermission(a.Id, new(true, false, true));
        try { await a.Producer.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 2)); }
        catch (WebSocketException) { }
        // A queued client control can make the receiver close before the sender's best-effort
        // DENIED_CAPTURE text. Both are safe; neither permits another binary frame.
        await a.Viewer.RevokedWithoutBinary();
        await Check.Until(() => f.Broker.Counters(a.Id.RunId).Dropped >= 1);
        Check.Equal(1, a.Viewer.BinaryCount, "no later binary after capture revocation");
        Check.Equal(1L, f.Broker.Counters(a.Id.RunId).Sent, "sent counter unchanged");
        await Transfer(b.Producer, b.Viewer, SyntheticJpeg.Colors[1], 2);
    }
    private static async Task GrantRevoked()
    {
        await using var f = await LoopbackFixture.Start(); var run = await f.Ready();
        var sse = await f.Events("alice", "project-A"); await sse.Next();
        await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 1);
        f.Config["Visual:Workspaces:project-A:Owners:0"] = "revoked";
        f.CreateMetadata("alice", "project-A"); // queued invalidation must be discarded by server
        await sse.EndWithoutEntity();
        await run.Viewer.ClosedWithoutBinary();
        await Check.Until(() => !f.Broker.Counters(run.Id.RunId).ProducerAttached);
        using var snapshot = await f.Snapshot("alice", "project-A");
        Check.That(!snapshot.RootElement.GetProperty("enabled").GetBoolean() && snapshot.RootElement.GetProperty("tabs").GetArrayLength() == 0, "REST revoked, no fallback");
        Check.Equal(1, run.Viewer.BinaryCount, "grant revocation zero new frames");
        using var denied = await f.Request(LoopbackFixture.ViewerPath(run.Id));
        Check.Equal(HttpStatusCode.NotFound, denied.StatusCode, "grant revoked WS missing");
    }
    private static async Task MetadataGate()
    {
        await using var f = await LoopbackFixture.Start();
        var command = f.CreateMetadata("alice", "project-A");
        Check.That(f.Manager.ObserveTab("alice", Guid.NewGuid(), new(command.RunId, command.BrowserEpoch, command.TargetId,
            command.BrowserContextId, command.LeaseId, command.Generation, VisualTabStatus.Running, "dashboard",
            VisualReadiness.Ready, new(true, true), CaptureRequested: true)).IsSuccess, "synthetic observation accepted");
        using var snapshot = await f.Snapshot("alice", "project-A");
        var tab = snapshot.RootElement.GetProperty("tabs")[0];
        Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean(), "CaptureRequested is NOT authority");
        using var frames = await f.Request($"tabs/{tab.GetProperty("tabId").GetString()}/frames?workspaceId=project-A");
        Check.Equal(HttpStatusCode.NotFound, frames.StatusCode, "CORE metadata tab cannot attach to socket broker");
        var socketRun = await f.Ready();
        await Transfer(socketRun.Producer, socketRun.Viewer, SyntheticJpeg.Colors[0], 1);
        using var after = await f.Snapshot("alice", "project-A");
        Check.Equal(1, after.RootElement.GetProperty("tabs").GetArrayLength(), "socket hello/frame does not add CORE tab");
        Check.That(!after.RootElement.GetRawText().Contains(socketRun.Id.RunId, StringComparison.Ordinal), "no fabricated full E2E correlation");
    }
    private static async Task MetadataScope()
    {
        await using var f = await LoopbackFixture.Start();
        var own = f.CreateMetadata("alice", "project-A");
        f.CreateMetadata("bob", "project-A"); f.CreateMetadata("alice", "project-C");
        using var spoof = await f.Request("sessions?workspaceId=project-A&owner=bob&ownerUserId=bob");
        using var json = JsonDocument.Parse(await spoof.Content.ReadAsStringAsync());
        Check.Equal("alice", json.RootElement.GetProperty("ownerUserId").GetString()!, "query cannot change caller");
        Check.Equal(own.RunId, json.RootElement.GetProperty("runs")[0].GetProperty("runId").GetGuid(), "only caller data");
        Check.Equal(1, json.RootElement.GetProperty("runs").GetArrayLength(), "no foreign owner row");
        foreach (var selector in new[] { "project-C", "project-a", "project-A&workspaceId=project-A", "" })
        {
            using var denied = await f.Snapshot("alice", selector);
            Check.That(!denied.RootElement.GetProperty("enabled").GetBoolean() && denied.RootElement.GetProperty("runs").GetArrayLength() == 0, "invalid/ungranted never falls back");
            var sse = await f.Events("alice", selector);
            var ready = await sse.Next();
            Check.That(!ready.Data.GetProperty("enabled").GetBoolean(), "denied SSE ready has no scope subscription");
        }
    }
    private static async Task TwoFactor()
    {
        await using var f = await LoopbackFixture.Start(); var a = await f.Ready(); var b = await f.Ready("bob", "project-B");
        await Task.WhenAll(Transfer(a.Producer, a.Viewer, SyntheticJpeg.Colors[0], 1), Transfer(b.Producer, b.Viewer, SyntheticJpeg.Colors[1], 1));
        await a.Producer.Json(new { op = "state", status = "TwoFactor", ready = true, visible = true, focused = true, composited = true });
        await Check.Until(() => f.Broker.AuditSnapshot().Any(e => e.RunId == a.Id.RunId && e.Code == "STATE_BLOCKED"));
        await a.Viewer.RevokedWithoutBinary();
        await a.Producer.Json(new { op = "state", status = "Running", ready = true, visible = true, focused = true, composited = true });
        using var response = await f.Request(LoopbackFixture.ViewerPath(a.Id));
        Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "privacy block latches; producer cannot reauthorize");
        Check.Equal(1, a.Viewer.BinaryCount, "no frames of synthetic twofactor state");
        await Transfer(b.Producer, b.Viewer, SyntheticJpeg.Colors[1], 2);
    }
    private static async Task FlagRevoked(string flag)
    {
        await using var f = await LoopbackFixture.Start(); var run = await f.Ready();
        await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 1);
        f.Config[flag] = "false";
        await run.Viewer.RevokedWithoutBinary();
        await Check.Until(() => !f.Broker.Counters(run.Id.RunId).ProducerAttached);
        Check.Equal(1, run.Viewer.BinaryCount, "active feature gate sends no more pixels");
        using var response = await f.Request(LoopbackFixture.ViewerPath(run.Id));
        Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "revoked flag blocks future connections");
    }
    private static async Task SseReconnect()
    {
        await using var f = await LoopbackFixture.Start();
        var first = await f.Events("alice", "project-A"); await first.Next();
        var metadata = f.CreateMetadata("alice", "project-A");
        for (var i = 0; i < 4; i++) await first.Next();
        await first.DisposeAsync();
        Check.That(f.Manager.TransitionRun("alice", Guid.NewGuid(), metadata.RunId, VisualRunStatus.Open).IsSuccess, "metadata transition during SSE disconnect");
        var second = await f.Events("alice", "project-A");
        var ready = await second.Next(); Check.Equal("ready", ready.Event, "reconnect bootstraps, no invented replay");
        using var snapshot = await f.Snapshot("alice", "project-A");
        Check.Equal(1, snapshot.RootElement.GetProperty("runs").GetArrayLength(), "snapshot no duplicate after reconnect");
        Check.Equal("Open", snapshot.RootElement.GetProperty("runs")[0].GetProperty("status").GetString()!, "snapshot catches disconnected transition");
        Check.Equal(ready.Data.GetProperty("version").GetInt64(), snapshot.RootElement.GetProperty("version").GetInt64(), "ready/snapshot cursor boundary");
    }
    private static async Task HostReconnect()
    {
        var previousId = ""; var previousToken = ""; Guid generation;
        await using (var old = await LoopbackFixture.Start())
        {
            var run = await old.Ready(); previousId = run.Id.RunId; previousToken = run.Token;
            var metadata = old.CreateMetadata("alice", "project-A");
            generation = old.Manager.SnapshotScoped("alice", "project-A").ServerGeneration;
            await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 1);
            using var timeout = new CancellationTokenSource(5000);
            await old.App.StopAsync(timeout.Token); await run.Viewer.ClosedWithoutBinary();
        }
        await using var fresh = await LoopbackFixture.Start();
        using var empty = await fresh.Snapshot("alice", "project-A");
        Check.Equal(0, empty.RootElement.GetProperty("runs").GetArrayLength(), "fresh synthetic host has no durable runtime/adoption");
        Check.That(empty.RootElement.GetProperty("serverGeneration").GetGuid() != generation, "new metadata generation");
        var replacement = await fresh.Ready();
        Check.That(replacement.Id.RunId != previousId && replacement.Token != previousToken, "new provisioned identity and secret");
        var events = await fresh.Events("alice", "project-A"); Check.Equal("ready", (await events.Next()).Event, "SSE reconnect to new host");
        await Transfer(replacement.Producer, replacement.Viewer, SyntheticJpeg.Colors[2], 1);
    }
    private static async Task Shutdown()
    {
        await using var f = await LoopbackFixture.Start(); var run = await f.Ready();
        var sse = await f.Events("alice", "project-A"); await sse.Next();
        await Transfer(run.Producer, run.Viewer, SyntheticJpeg.Colors[0], 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await f.App.StopAsync(timeout.Token);
        await run.Viewer.ClosedWithoutBinary(); await run.Producer.ClosedWithoutBinary(); await sse.EndWithoutEntity();
        Check.That(!f.Broker.Counters(run.Id.RunId).ProducerAttached && f.Broker.Counters(run.Id.RunId).Viewers == 0, "fixture shutdown cleanup");
    }
}
