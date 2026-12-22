using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OwlAgents.Api.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.VisualCoordinator.Tests;

internal static class Scenarios
{
    internal static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        foreach (var environment in new[] { "Production", "Development", "visualsocketsynthetic" })
            yield return ("disabled_environment_" + environment, Sync(() => {
                using var f = new Fixture(environment: environment);
                Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
                Check.Equal(0, f.Broker.AuditSnapshot().Length);
            }));
        yield return ("constructor_options_absent_is_inert", Sync(() => {
            using var f = new Fixture();
            using var coordinator = new VisualSyntheticSessionCoordinator(f.Core, f.Broker,
                new EnvironmentStub("VisualSocketSynthetic"), (_, _) => true);
            Check.Missing(coordinator.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
            Check.Equal(0, f.Broker.AuditSnapshot().Length);
        }));
        yield return ("default_optin_off", Sync(() => {
            using var f = new Fixture(enabled: false);
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
        }));
        foreach (var lane in new[] { "broker", "core" })
            yield return ("disabled_" + lane, Sync(() => {
                using var f = new Fixture(brokerEnabled: lane != "broker", coreEnabled: lane != "core");
                Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
            }));
        yield return ("authenticated_identity_and_host_grant_required", Sync(() => {
            using var f = new Fixture();
            foreach (var caller in new[] { new Caller("alice", false), new Caller("alice", true, null), new Caller("owl", false), new Caller("mallory") })
                Check.Missing(f.Coordinator.ProvisionFixture(caller, Fixture.Command(), TimeSpan.FromSeconds(30), true));
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), Fixture.Command("project-C"), TimeSpan.FromSeconds(30), true));
            Check.Equal(0, f.Core.Snapshot("alice").Runs.Count);
        }));
        yield return ("capture_requested_never_grants_and_lease_secret_redacted", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision(); var p = f.Accept(c, l);
            Check.That(f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c)));
            var tab = f.Core.GetTabScoped("alice", c.WorkspaceId, l.Correlation.TabId).Value!;
            Check.That(!tab.Capture.Allowed && tab.Capture.Mode == "NONE" && tab.StreamState == "DENIED_CAPTURE");
            Check.That(!f.Correlate(c, l).Value!.SyntheticFixtureFramesAllowed);
            var json = JsonSerializer.Serialize(l);
            Check.That(!json.Contains(l.Token) && !l.ToString().Contains(l.Token));
            Check.That(!JsonSerializer.Serialize(f.Broker.AuditSnapshot()).Contains(l.Token));
        }));
        yield return ("identity_guid_hash_and_empty_ttl_rejections", Sync(() => {
            using var f = new Fixture(); var c = Fixture.Command();
            foreach (var invalid in new[] { c with { RunId = Guid.Empty }, c with { TargetId = "https://example.invalid/?secret" },
                c with { BrowserEpoch = "epoch:wrong" }, c with { BrowserContextId = "context/foreign" }, c with { Generation = 0 } })
                Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), invalid, TimeSpan.FromSeconds(30)));
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), c, TimeSpan.Zero));
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), c, TimeSpan.FromMinutes(6)));
            var (_, l) = f.Provision();
            Check.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(l.Correlation.BrowserEpoch + ":" + l.Correlation.TargetId)))[..24], l.Correlation.TabId);
            Check.That(Guid.TryParseExact(l.Correlation.RunId.ToString("D"), "D", out _));
        }));
        yield return ("no_adoption_of_existing_core_or_duplicate_run", Sync(() => {
            using var f = new Fixture(); var c = Fixture.Command();
            Check.That(f.Core.CreateSyntheticRun("alice", Guid.NewGuid(), c).IsSuccess);
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), c, TimeSpan.FromSeconds(30), true));
            Check.Equal(0, f.Broker.AuditSnapshot().Length);
            var (fresh, _) = f.Provision();
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), fresh, TimeSpan.FromSeconds(30), true));
        }));
        yield return ("broker_identity_collision_rolls_back_without_metadata", Sync(() => {
            using var f = new Fixture(); var (c, _) = f.Provision(); var foreign = Fixture.Command("project-B") with { BrowserEpoch = c.BrowserEpoch };
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("bob"), foreign, TimeSpan.FromSeconds(30), true));
            Check.Equal(0, f.Core.Snapshot("bob").Runs.Count);
        }));
        yield return ("core_capacity_failure_retires_private_broker_slot", Sync(() => {
            using var f = new Fixture(maxWorkers: 1); f.Provision();
            var c = Fixture.Command();
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), c, TimeSpan.FromSeconds(30), true));
            Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
            Check.Equal(1, f.Core.Snapshot("alice").Runs.Count);
        }));
        yield return ("token_owner_workspace_lease_generation_exact_and_single_use", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision(frames: true);
            VisualSyntheticResult<VisualSyntheticProducer> Try(string o, string w, Guid lease, long generation, string token) =>
                f.Coordinator.AcceptFixtureProducer(new Caller(o), w, c.RunId, lease, generation, token);
            Check.Missing(Try("bob", c.WorkspaceId, c.LeaseId, 1, l.Token));
            Check.Missing(Try("alice", "project-B", c.LeaseId, 1, l.Token));
            Check.Missing(Try("alice", c.WorkspaceId, Guid.NewGuid(), 1, l.Token));
            Check.Missing(Try("alice", c.WorkspaceId, c.LeaseId, 2, l.Token));
            Check.Missing(Try("alice", c.WorkspaceId, c.LeaseId, 1, new string('0', 64)));
            Check.Equal(200, Try("alice", c.WorkspaceId, c.LeaseId, 1, l.Token).StatusCode);
            Check.Missing(Try("alice", c.WorkspaceId, c.LeaseId, 1, l.Token));
        }));
        yield return ("concurrent_accept_has_one_winner", async () => {
            using var f = new Fixture(); var (c, l) = f.Provision();
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
                f.Coordinator.AcceptFixtureProducer(new Caller("alice"), c.WorkspaceId, c.RunId, c.LeaseId, 1, l.Token))));
            Check.Equal(1, results.Count(r => r.IsSuccess)); Check.Equal(7, results.Count(r => r.StatusCode == 404));
        });
        yield return ("correlation_mismatch_foreign_absent_same_private_404", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision();
            var expected = JsonSerializer.Serialize(new VisualSyntheticResult<VisualSyntheticCorrelation>(404));
            foreach (var result in new[] { f.Correlate(c, l, "bob"), f.Correlate(c with { WorkspaceId = "project-B" }, l),
                f.Correlate(c with { RunId = Guid.NewGuid() }, l), f.Correlate(c with { TargetId = "foreign" }, l),
                f.Correlate(c with { BrowserEpoch = "foreign" }, l),
                f.Coordinator.Correlate(new Caller("alice"), c.WorkspaceId, c.RunId, c.BrowserEpoch, c.TargetId, new string('0', 24)) })
            { Check.Missing(result); Check.Equal(expected, JsonSerializer.Serialize(result)); }
            Check.Equal(200, f.Correlate(c, l).StatusCode); // Wrong lookup must not destroy a valid lease.
        }));
        foreach (var mismatch in new[] { "epoch", "target", "context", "lease", "generation" })
            yield return ("producer_invalidates_" + mismatch + "_no_adoption", Sync(() => {
                using var f = new Fixture(); var (c, l) = f.Provision(frames: true); var p = f.Accept(c, l);
                var o = Fixture.Observation(c);
                o = mismatch switch { "epoch" => o with { BrowserEpoch = "new-epoch" }, "target" => o with { TargetId = "other" },
                    "context" => o with { BrowserContextId = "other" }, "lease" => o with { LeaseId = Guid.NewGuid() },
                    _ => o with { Generation = 2 } };
                Check.That(!f.Coordinator.ObserveFixtureProducer(p, o));
                Check.Missing(f.Correlate(c, l));
                Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
                Check.Equal(0, f.Core.SnapshotScoped("alice", c.WorkspaceId).Tabs.Count);
                Check.Equal(mismatch == "epoch" ? VisualRunStatus.Crashed : VisualRunStatus.Preserved, f.Core.GetRun("alice", c.RunId).Value!.Status);
                Check.That(!f.Coordinator.HeartbeatFixtureProducer(p, 1));
                Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), c, TimeSpan.FromSeconds(30), true));
                Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), Fixture.Command() with { BrowserEpoch = c.BrowserEpoch }, TimeSpan.FromSeconds(30), true));
            }));
        yield return ("external_core_invalidation_sweep_denies_transport", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision(frames: true); var p = f.Accept(c, l);
            f.Core.ObserveTab("alice", Guid.NewGuid(), Fixture.Observation(c) with { BrowserEpoch = "external-epoch" });
            f.Coordinator.Sweep(); Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
            Check.That(!f.Coordinator.PublishFixtureFrame(p, Frame(1, 1))); Check.Missing(f.Correlate(c, l));
        }));
        yield return ("heartbeat_crash_five_seconds_and_cross_workspace_survival", Sync(() => {
            var clock = new Clock(); using var f = new Fixture(clock);
            var (a, la) = f.Provision(frames: true); var pa = f.Accept(a, la);
            var (b, lb) = f.Provision(workspace: "project-B", frames: true); var pb = f.Accept(b, lb);
            clock.Advance(TimeSpan.FromSeconds(4)); Check.That(f.Coordinator.HeartbeatFixtureProducer(pb, 1));
            clock.Advance(TimeSpan.FromSeconds(1)); f.Coordinator.Sweep();
            Check.Equal(VisualRunStatus.Crashed, f.Core.GetRun("alice", a.RunId).Value!.Status);
            Check.Equal(VisualReason.WorkerGone, f.Core.GetRun("alice", a.RunId).Value!.Reason);
            Check.Equal(0, f.Core.SnapshotScoped("alice", "project-A").Tabs.Count);
            Check.That(!f.Coordinator.HeartbeatFixtureProducer(pa, 1)); Check.Equal(200, f.Correlate(b, lb).StatusCode);
            Check.That(f.Broker.Counters(b.RunId.ToString("D")).ProducerAttached);
        }));
        yield return ("replayed_heartbeat_does_not_extend_deadline", Sync(() => {
            var clock = new Clock(); using var f = new Fixture(clock); var (c, l) = f.Provision(); var p = f.Accept(c, l);
            Check.That(f.Coordinator.HeartbeatFixtureProducer(p, 5)); clock.Advance(TimeSpan.FromSeconds(4));
            Check.That(!f.Coordinator.HeartbeatFixtureProducer(p, 5)); Check.That(!f.Coordinator.HeartbeatFixtureProducer(p, 4));
            clock.Advance(TimeSpan.FromSeconds(1)); f.Coordinator.Sweep(); Check.Missing(f.Correlate(c, l));
        }));
        yield return ("fixture_disconnect_crash_and_independent_owner_survival", Sync(() => {
            using var f = new Fixture(); var (a, la) = f.Provision(); var pa = f.Accept(a, la);
            var (b, lb) = f.Provision("bob"); f.Accept(b, lb, "bob");
            f.Coordinator.DisconnectFixtureProducer(pa); f.Coordinator.DisconnectFixtureProducer(pa);
            Check.Equal(VisualRunStatus.Crashed, f.Core.GetRun("alice", a.RunId).Value!.Status);
            Check.Missing(f.Correlate(a, la)); Check.Equal(200, f.Correlate(b, lb, "bob").StatusCode);
            var (fresh, lf) = f.Provision(); f.Accept(fresh, lf); Check.Equal(200, f.Correlate(fresh, lf).StatusCode);
        }));
        foreach (var active in new[] { false, true })
            yield return ("absolute_lease_expiry_" + (active ? "active" : "before_accept"), Sync(() => {
                var clock = new Clock(); using var f = new Fixture(clock); var (c, l) = f.Provision(ttl: TimeSpan.FromSeconds(3));
                VisualSyntheticProducer? p = active ? f.Accept(c, l) : null;
                clock.Advance(TimeSpan.FromSeconds(2)); if (p is not null) Check.That(f.Coordinator.HeartbeatFixtureProducer(p, 1));
                clock.Advance(TimeSpan.FromSeconds(1)); f.Coordinator.Sweep(); Check.Missing(f.Correlate(c, l));
                Check.Missing(f.Coordinator.AcceptFixtureProducer(new Caller("alice"), c.WorkspaceId, c.RunId, c.LeaseId, 1, l.Token));
                Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
            }));
        yield return ("utc_rollback_cannot_extend_monotonic_lease", Sync(() => {
            var clock = new Clock(); using var f = new Fixture(clock); var (c, l) = f.Provision(ttl: TimeSpan.FromSeconds(2));
            clock.RewindUtc(TimeSpan.FromHours(1)); clock.Advance(TimeSpan.FromSeconds(2)); f.Coordinator.Sweep();
            Check.Missing(f.Correlate(c, l));
        }));
        foreach (var active in new[] { false, true })
            yield return ("revocation_" + (active ? "active" : "unconsumed_token"), Sync(() => {
                using var f = new Fixture(); var (c, l) = f.Provision(frames: true);
                var p = active ? f.Accept(c, l) : null;
                Check.That(!f.Coordinator.RevokeFixture(new Caller("bob"), c.WorkspaceId, c.RunId));
                Check.That(f.Coordinator.RevokeFixture(new Caller("alice"), c.WorkspaceId, c.RunId));
                Check.Missing(f.Correlate(c, l)); Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
                Check.Missing(f.Coordinator.AcceptFixtureProducer(new Caller("alice"), c.WorkspaceId, c.RunId, c.LeaseId, 1, l.Token));
                if (p is not null) Check.That(!f.Coordinator.PublishFixtureFrame(p, Frame(1, 1)));
                Check.Equal(VisualRunStatus.Preserved, f.Core.GetRun("alice", c.RunId).Value!.Status);
            }));
        yield return ("host_grant_revocation_sweep_and_no_regrant_revival", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision(frames: true); var p = f.Accept(c, l);
            f.Grants[("alice", c.WorkspaceId)] = false; f.Coordinator.Sweep();
            f.Grants[("alice", c.WorkspaceId)] = true; Check.Missing(f.Correlate(c, l));
            Check.That(!f.Coordinator.HeartbeatFixtureProducer(p, 1));
        }));
        yield return ("unknown_status_fail_closed_and_safe_route_never_echoes_url", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision(frames: true); var p = f.Accept(c, l);
            Check.That(f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c) with { SafeRoute = "https://example.invalid/?private=secret" }));
            Check.That(f.Core.GetTabScoped("alice", c.WorkspaceId, l.Correlation.TabId).Value!.SafeRoute is null);
            Check.That(!f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c) with { Status = (VisualTabStatus)99 }));
            Check.Missing(f.Correlate(c, l)); Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
        }));
        yield return ("twofactor_privacy_latch_never_restored_by_running", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision(frames: true); var p = f.Accept(c, l);
            Check.That(!f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c) with { Status = VisualTabStatus.TwoFactor }));
            Check.That(!f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c)));
            Check.Equal(VisualReason.AwaitingTwoFactor, f.Core.GetRun("alice", c.RunId).Value!.Reason);
            Check.Missing(f.Correlate(c, l));
        }));
        yield return ("producer_capability_cannot_cross_coordinators", Sync(() => {
            using var a = new Fixture(); using var b = new Fixture(); var (c, l) = a.Provision(); var p = a.Accept(c, l);
            Check.That(!b.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c)));
            Check.That(!b.Coordinator.HeartbeatFixtureProducer(p, 1));
            Check.Equal(200, a.Correlate(c, l).StatusCode);
        }));
        yield return ("dispose_revokes_and_does_not_reissue", Sync(() => {
            using var f = new Fixture(); var (c, l) = f.Provision(); var p = f.Accept(c, l); f.Dispose(); f.Dispose();
            Check.Missing(f.Correlate(c, l)); Check.That(!f.Coordinator.HeartbeatFixtureProducer(p, 1));
            Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
            Check.Missing(f.Coordinator.ProvisionFixture(new Caller("alice"), Fixture.Command(), TimeSpan.FromSeconds(30), true));
        }));
        yield return ("real_time_fixture_heartbeat_timeout", async () => {
            using var f = new Fixture(heartbeat: TimeSpan.FromMilliseconds(120)); var (c, l) = f.Provision(); f.Accept(c, l);
            await Task.Delay(160); f.Coordinator.Sweep(); Check.Equal(VisualRunStatus.Crashed, f.Core.GetRun("alice", c.RunId).Value!.Status);
            Check.Missing(f.Correlate(c, l));
        });
        yield return ("loopback_old_ingest_cannot_consume_fixture_token", OldIngestRejected);
        yield return ("loopback_crash_propagates_core_sse_and_rest", CrashPropagation);
        yield return ("loopback_four_scopes_core_rest_and_ws_same_identity", FourScopes);
        yield return ("loopback_readiness_focus_composition_are_only_restrictions", ReadinessRestrictions);
        yield return ("loopback_default_capture_denied_and_uniform_http404", HttpPrivacy);
        yield return ("loopback_revocation_flush_no_later_binary_other_workspace_continues", WireRevocation);
    }

    private static Func<Task> Sync(Action a) => () => { a(); return Task.CompletedTask; };
    private static byte[] Frame(uint seq, byte marker)
    {
        // Structural fixture JPEG envelope, not a codec/pixel assertion. No framebuffer/real image.
        byte[] jpeg = [255,216,255,192,0,11,8,0,1,0,1,1,1,17,0,255,218,0,8,1,1,0,0,63,0,marker,255,217];
        var frame = new byte[26 + jpeg.Length]; frame[0] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), 1); BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), 1);
        BinaryPrimitives.WriteSingleBigEndian(frame.AsSpan(6), 1); BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(10), seq);
        BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(14), 1); BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(22), (uint)jpeg.Length);
        jpeg.CopyTo(frame, 26); return frame;
    }
    private static async Task Want(Fixture f, VisualSyntheticProducer p, ClientWebSocket ws)
    {
        await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes("{\"op\":\"want\",\"n\":1}")), WebSocketMessageType.Text, true, CancellationToken.None);
        using var sink = new ControlSink();
        var end = DateTime.UtcNow.AddSeconds(2);
        while (!sink.Messages.Any(m => m.Contains("\"want\"")))
        {
            await f.Coordinator.SendFixtureDemandAsync(p, sink, CancellationToken.None);
            if (DateTime.UtcNow >= end) throw new Exception("no producer demand");
            await Task.Delay(10);
        }
    }
    private static async Task<(WebSocketMessageType Type, byte[] Bytes)> Receive(ClientWebSocket ws)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var buffer = new MemoryStream(); var bytes = new byte[8192]; WebSocketReceiveResult r;
        do { r = await ws.ReceiveAsync(new ArraySegment<byte>(bytes), timeout.Token); buffer.Write(bytes, 0, r.Count); } while (!r.EndOfMessage);
        return (r.MessageType, buffer.ToArray());
    }
    private static async Task<(WebSocketMessageType Type, byte[] Bytes)> ReceiveRevoked(ClientWebSocket ws)
    {
        try { return await Receive(ws); }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            // Existing viewer sender/receiver race: terminal transport abort is safe, not graceful-close PASS.
            Console.WriteLine("REVOKED_TERMINAL_PREMATURE_CLOSE");
            return (WebSocketMessageType.Close, []);
        }
    }
    private static async Task FourScopes()
    {
        await using var host = await Loopback.Start(); var f = host.State;
        var rows = new List<(string Owner, CreateVisualRun C, VisualSyntheticLease L, VisualSyntheticProducer P, ClientWebSocket W)>();
        foreach (var owner in new[] { "alice", "bob" }) foreach (var workspace in new[] { "project-A", "project-B" })
        {
            var (c, l) = f.Provision(owner, workspace, true); var p = f.Accept(c, l, owner);
            Check.That(f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c), fixtureComposited: true));
            rows.Add((owner, c, l, p, await host.Viewer(l, owner)));
        }
        Check.Equal(4, rows.Select(r => r.L.Correlation.TabId).Distinct().Count());
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i]; f.Coordinator.HeartbeatFixtureProducer(r.P, 1);
            using var response = await host.Get("sessions?workspaceId=" + r.C.WorkspaceId, r.Owner);
            Check.Equal(HttpStatusCode.OK, response.StatusCode); Check.That(response.Headers.CacheControl?.NoStore == true);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement; Check.Equal(r.Owner, root.GetProperty("ownerUserId").GetString());
            Check.Equal(r.C.WorkspaceId, root.GetProperty("workspaceId").GetString());
            Check.Equal(1, root.GetProperty("runs").GetArrayLength());
            Check.Equal(r.C.RunId, root.GetProperty("runs")[0].GetProperty("runId").GetGuid());
            var tab = root.GetProperty("tabs")[0]; Check.Equal(r.L.Correlation.TabId, tab.GetProperty("tabId").GetString());
            Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean());
            Check.Equal(200, f.Correlate(r.C, r.L, r.Owner).StatusCode);
            await Want(f, r.P, r.W); var frame = Frame(1, (byte)(i + 1));
            Check.That(f.Coordinator.PublishFixtureFrame(r.P, frame)); var received = await Receive(r.W);
            Check.Equal(WebSocketMessageType.Binary, received.Type); Check.That(frame.SequenceEqual(received.Bytes));
            Check.Equal(1L, f.Broker.Counters(r.C.RunId.ToString("D")).Sent);
        }
        // Broker hello is a private reservation, not a network producer. Old ingest cannot use fixture token.
        Check.That(rows.All(r => !r.L.Correlation.CoreCaptureAllowed));
    }
    private static async Task OldIngestRejected()
    {
        await using var host = await Loopback.Start(); var f = host.State; var (c, l) = f.Provision(frames: true);
        var ws = await host.OldIngest("alice");
        await ws.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(new { op = "hello", token = l.Token,
            runId = c.RunId.ToString("D"), browserEpoch = c.BrowserEpoch, targetId = c.TargetId })),
            WebSocketMessageType.Text, true, CancellationToken.None);
        Check.Equal(WebSocketMessageType.Close, (await ReceiveRevoked(ws)).Type);
        f.Accept(c, l); Check.Equal(200, f.Correlate(c, l).StatusCode);
    }
    private static async Task CrashPropagation()
    {
        await using var host = await Loopback.Start(); var f = host.State; var (c, l) = f.Provision(); var p = f.Accept(c, l);
        using var response = await host.Get("events?workspaceId=project-A");
        Check.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        async Task<string> Event()
        {
            string? name = null;
            while (true)
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null) throw new Exception("SSE ended early");
                if (line.StartsWith("event: ")) name = line[7..];
                if (line.Length == 0 && name is not null) return name;
            }
        }
        Check.Equal("ready", await Event());
        f.Coordinator.DisconnectFixtureProducer(p);
        foreach (var kind in new[] { "worker", "run", "window", "tab" }) Check.Equal(kind, await Event());
        using var snapshot = await host.Get("sessions?workspaceId=project-A");
        using var json = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync());
        Check.Equal("Crashed", json.RootElement.GetProperty("runs")[0].GetProperty("status").GetString());
        Check.Equal(0, json.RootElement.GetProperty("tabs").GetArrayLength());
        Check.That(!f.Broker.Counters(c.RunId.ToString("D")).ProducerAttached);
    }
    private static async Task ReadinessRestrictions()
    {
        await using var host = await Loopback.Start(); var f = host.State;
        var (c, l) = f.Provision(frames: true); var p = f.Accept(c, l);
        foreach (var (observation, composited) in new[] {
            (Fixture.Observation(c), false), (Fixture.Observation(c) with { Readiness = VisualReadiness.Unknown }, true),
            (Fixture.Observation(c) with { Focus = new(false, true) }, true),
            (Fixture.Observation(c) with { Focus = new(true, false) }, true),
            (Fixture.Observation(c) with { Status = VisualTabStatus.Blocked }, true) })
        {
            Check.That(f.Coordinator.ObserveFixtureProducer(p, observation, composited));
            using var denied = await host.Get($"tabs/{l.Correlation.TabId}/frames?workspaceId={c.WorkspaceId}");
            Check.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        Check.That(f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c, requested: false), fixtureComposited: true));
        var ws = await host.Viewer(l, "alice"); // Host opt-in permits fixture frames even though CaptureRequested=false.
        await Want(f, p, ws); Check.That(f.Coordinator.PublishFixtureFrame(p, Frame(1, 1)));
        Check.Equal(WebSocketMessageType.Binary, (await Receive(ws)).Type);
        Check.That(!f.Core.GetTabScoped("alice", c.WorkspaceId, l.Correlation.TabId).Value!.Capture.Allowed);
    }
    private static async Task HttpPrivacy()
    {
        await using var host = await Loopback.Start(); var f = host.State;
        var (c, l) = f.Provision(); var p = f.Accept(c, l);
        Check.That(f.Coordinator.ObserveFixtureProducer(p, Fixture.Observation(c)));
        foreach (var (owner, workspace, tab) in new[] { ("alice", c.WorkspaceId, l.Correlation.TabId),
            ("bob", c.WorkspaceId, l.Correlation.TabId), ("alice", "project-B", l.Correlation.TabId),
            ("alice", c.WorkspaceId, new string('0', 24)) })
        {
            using var response = await host.Get($"tabs/{tab}/frames?workspaceId={workspace}", owner);
            Check.Equal(HttpStatusCode.NotFound, response.StatusCode); Check.Equal("", await response.Content.ReadAsStringAsync());
            Check.That(response.Headers.CacheControl?.NoStore == true);
        }
        using var snapshot = await host.Get("sessions?workspaceId=" + c.WorkspaceId);
        Check.That(!(await snapshot.Content.ReadAsStringAsync()).Contains(l.Token));
    }
    private static async Task WireRevocation()
    {
        await using var host = await Loopback.Start(); var f = host.State;
        var (a, la) = f.Provision(frames: true); var pa = f.Accept(a, la);
        var (b, lb) = f.Provision(workspace: "project-B", frames: true); var pb = f.Accept(b, lb);
        f.Coordinator.ObserveFixtureProducer(pa, Fixture.Observation(a), fixtureComposited: true);
        f.Coordinator.ObserveFixtureProducer(pb, Fixture.Observation(b), fixtureComposited: true);
        var wa = await host.Viewer(la, "alice"); var wb = await host.Viewer(lb, "alice");
        await Want(f, pa, wa); Check.That(f.Coordinator.PublishFixtureFrame(pa, Frame(1, 1)));
        Check.Equal(WebSocketMessageType.Binary, (await Receive(wa)).Type); // Drain complete prior send before revocation.
        await Want(f, pa, wa); // Reserve fresh credit to prove revocation flush, not absence of demand.
        Check.That(f.Coordinator.RevokeFixture(new Caller("alice"), a.WorkspaceId, a.RunId));
        Check.That(!f.Coordinator.PublishFixtureFrame(pa, Frame(2, 1)));
        var denied = await ReceiveRevoked(wa); Check.That(denied.Type != WebSocketMessageType.Binary);
        if (denied.Type == WebSocketMessageType.Text)
        {
            using var json = JsonDocument.Parse(denied.Bytes);
            Check.Equal("DENIED_CAPTURE", json.RootElement.GetProperty("streamState").GetString());
            Check.Equal(WebSocketMessageType.Close, (await ReceiveRevoked(wa)).Type);
        }
        Check.Equal(1L, f.Broker.Counters(a.RunId.ToString("D")).Sent);
        Check.That(!f.Broker.Counters(a.RunId.ToString("D")).CaptureDemand);
        await Want(f, pb, wb); var second = Frame(1, 2); Check.That(f.Coordinator.PublishFixtureFrame(pb, second));
        var receivedB = await Receive(wb);
        Check.That(second.SequenceEqual(receivedB.Bytes));
        Check.Equal(200, f.Correlate(b, lb).StatusCode);
    }
}
