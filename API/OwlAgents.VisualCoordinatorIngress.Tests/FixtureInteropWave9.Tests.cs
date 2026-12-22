using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using OwlAgents.VisualEndToEnd.Tests;

namespace OwlAgents.VisualCoordinatorIngress.Tests.InteropWave9;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class FixtureInteropWave9Tests
{
    private static readonly List<object> Reports = [];
    internal static async Task<int> Run(string path)
    {
        var output = Path.GetFullPath(path);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!output.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(Path.GetDirectoryName(output))) return 2;
        using var process = Process.GetCurrentProcess();
        var started = DateTimeOffset.UtcNow; var failed = 0; var rows = new List<object>();
        foreach (var (name, test) in All())
        {
            var time = Stopwatch.StartNew();
            try { await test(); rows.Add(new { name, status = "PASS", ms = time.ElapsedMilliseconds }); Console.WriteLine("PASS " + name); }
            catch (Exception ex) { failed++; rows.Add(new { name, status = "FAIL", ms = time.ElapsedMilliseconds, errorType = ex.GetType().Name, errorSite = ex.StackTrace });
                Console.WriteLine("FAIL " + name + " " + ex.GetType().Name); }
        }
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { scope = "WAVE9_PRIVATE_PROCESS_FIXTURE_INTEROP_ONLY",
            p0 = "NO_GO", os = "NO_GO", demo = "NO_GO", mutations = "NO_GO_FOR_MUTATIONS", started, ended = DateTimeOffset.UtcNow,
            processId = process.Id, creationDateUtc = process.StartTime.ToUniversalTime(), passed = rows.Count - failed, failed, skipped = 0,
            fixtureBoundAddresses = FixtureInteropWave9Child.BoundAddresses, childCleanups = FixtureInteropWave9Child.Cleanups, sanitizedEvidence = Reports, tests = rows
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"RESULT {rows.Count - failed} PASS / {failed} FAIL / 0 SKIP");
        return failed == 0 ? 0 : 1;
    }

    private static IEnumerable<(string Name, Func<Task> Test)> All()
    {
        yield return ("private_process_bootstrap_real_token_ws_accepted_observed_frame", async () => {
            await using var host = await FixtureInteropWave9Child.Start();
            var spec = Spec("A"); var boot = await host.Provision([spec]); var lease = boot.GetProperty("leases")[0];
            Check.Equal(spec.runId, lease.GetProperty("binding").GetProperty("runId").GetString()!, "same runtime GUID, not a second identity");
            await using var p = await RuntimeProducer.Connect(lease);
            await using var v = await Connect(lease.GetProperty("viewer"));
            await Transfer(p, v, SyntheticJpeg.Colors[0], 1);
            var status = (await host.Inspect()).GetProperty("runs")[0];
            Check.That(status.GetProperty("producerAccepted").GetBoolean() && status.GetProperty("observed").GetBoolean(), "sanitized actual auth/state status");
            Check.Equal(1L, status.GetProperty("sentFrames").GetInt64(), "actual broker send");
            Check.That(!status.GetProperty("coreCaptureAllowed").GetBoolean(), "not production permission");
            Reports.Add(new { scenario = "one_process_real_token_ws", decodedJpegs = 1, actualAcceptedAck = true, actualObservedAck = true, status });
            var revoke = await host.Command("revoke", new { slot = "A" }); Check.Equal("revoked", FixtureInteropWave9Child.Event(revoke), "revoke ACK");
            await v.RevokedWithoutBinary();
            var stopped = await host.Command("shutdown"); Check.That(stopped.GetProperty("listenerClosed").GetBoolean(), "host port closed before result");
            await host.WaitExit(0);
        });
        yield return ("two_real_producers_two_viewers_credit_drop_pending_revoke_isolation", async () => {
            await using var host = await FixtureInteropWave9Child.Start();
            var boot = await host.Provision([Spec("A"), Spec("B")]); var a = boot.GetProperty("leases")[0]; var b = boot.GetProperty("leases")[1];
            await using var pa = await RuntimeProducer.Connect(a); await using var pb = await RuntimeProducer.Connect(b);
            await using var va = await Connect(a.GetProperty("viewer")); await using var vb = await Connect(b.GetProperty("viewer"));
            await pa.Peer.NoMessage(); await pb.Peer.NoMessage();
            await pa.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 1));
            await UntilStatus(host, "A", s => s.GetProperty("droppedFrames").GetInt64() == 1);
            await va.NoMessage();
            await Task.WhenAll(Transfer(pa, va, SyntheticJpeg.Colors[0], 2), Transfer(pb, vb, SyntheticJpeg.Colors[1], 1));
            await pa.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 3));
            await UntilStatus(host, "A", s => s.GetProperty("droppedFrames").GetInt64() == 2); await va.NoMessage();
            await va.Json(new { op = "config", maxWidth = 32, maxHeight = 24, maxFps = 1 });
            await Transfer(pa, va, SyntheticJpeg.Colors[0], 4);
            await va.Json(new { op = "want", n = 1 }); await pa.Peer.Control("want");
            await pa.Frame(SyntheticJpeg.Make(SyntheticJpeg.Colors[0], 5));
            var pending = await UntilStatus(host, "A", s => s.GetProperty("acceptedFrames").GetInt64() == 3);
            Check.Equal(2L, pending.GetProperty("sentFrames").GetInt64(), "third accepted frame is PENDING before revoke");
            var revoke = await host.Command("revoke", new { slot = "A" });
            Check.That(!revoke.GetProperty("alreadyTerminal").GetBoolean(), "first explicit revoke");
            await va.RevokedWithoutBinary();
            await Transfer(pb, vb, SyntheticJpeg.Colors[1], 2);
            var status = await host.Inspect(); var sa = Find(status, "A"); var sb = Find(status, "B");
            Check.Equal(2L, sa.GetProperty("sentFrames").GetInt64(), "pending A never sent after barrier");
            Check.That(!sa.GetProperty("captureDemand").GetBoolean() && !sa.GetProperty("live").GetBoolean(), "A flush and terminal");
            Check.Equal(2L, sb.GetProperty("sentFrames").GetInt64(), "B continues only B pixels");
            Reports.Add(new { scenario = "two_producers_two_viewers_pending_revoke", decodedJpegsA = 2, decodedJpegsB = 2,
                preRevokePending = pending, afterRevokeA = sa, continuingB = sb, newBinaryAfterRevokeA = 0 });
            Check.That(sb.GetProperty("producerAccepted").GetBoolean() && !sb.GetProperty("coreCaptureAllowed").GetBoolean(), "B synthetic only");
            var repeated = await host.Command("revoke", new { slot = "A" }); Check.That(repeated.GetProperty("alreadyTerminal").GetBoolean(), "revoke idempotent");
            await Denied(a.GetProperty("producer")); await Denied(a.GetProperty("viewer"));
            await host.Command("shutdown"); await host.WaitExit(0);
        });
        yield return ("bootstrap_reservation_is_not_producer_auth_ack", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")]);
            var lease = boot.GetProperty("leases")[0]; var reserved = Find(await host.Inspect(), "A");
            Check.That(reserved.GetProperty("producerReservedOrAttached").GetBoolean(), "wave6 broker reservation exists");
            Check.That(!reserved.GetProperty("producerAccepted").GetBoolean() && !reserved.GetProperty("observed").GetBoolean(), "reservation not LIVE auth");
            await Denied(lease.GetProperty("viewer"));
            await using var p = await RuntimeProducer.Connect(lease, eligible: false, observe: false);
            var acceptedOnly = Find(await host.Inspect(), "A");
            Check.That(acceptedOnly.GetProperty("producerAccepted").GetBoolean() && !acceptedOnly.GetProperty("observed").GetBoolean(),
                "accepted hello does NOT prove a state/observed ACK");
            await p.Json(lease.GetProperty("state")); await p.Peer.Control("observed");
            var observed = Find(await host.Inspect(), "A"); Check.That(observed.GetProperty("producerAccepted").GetBoolean(), "real accepted ACK corroborated");
            Check.That(observed.GetProperty("observed").GetBoolean() && !observed.GetProperty("ready").GetBoolean(), "false state committed, not silently upgraded");
            await Denied(lease.GetProperty("viewer"));
            await p.Json(State(lease, true, false, true, true)); await p.Peer.Control("observed"); await Denied(lease.GetProperty("viewer"));
            await p.Json(State(lease, true, true, false, true)); await p.Peer.Control("observed"); await Denied(lease.GetProperty("viewer"));
            await p.Json(State(lease, true, true, true, false)); await p.Peer.Control("observed"); await Denied(lease.GetProperty("viewer"));
            await p.Json(State(lease, true, true, true, true)); var ack = await p.Peer.Control("observed");
            using (var json = ack.Json()) Check.That(json.RootElement.GetProperty("sequence").GetInt64() >= 5, "observation ACK monotonic, not implicit frame credit");
            await using var v = await Connect(lease.GetProperty("viewer")); await p.Peer.NoMessage(); await Transfer(p, v, SyntheticJpeg.Colors[0], 1);
            await host.Command("shutdown"); await host.WaitExit(0);
        });
        yield return ("per_slot_role_credentials_cross_workspace_empty404_no_issuance", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A"), Spec("B")]);
            var a = boot.GetProperty("leases")[0]; var b = boot.GetProperty("leases")[1];
            await using var pa = await RuntimeProducer.Connect(a); await using var pb = await RuntimeProducer.Connect(b);
            var ap = a.GetProperty("producer"); var av = a.GetProperty("viewer"); var bp = b.GetProperty("producer"); var bv = b.GetProperty("viewer");
            foreach (var denied in new[] { (ap, av.GetProperty("url").GetString()!), (av, ap.GetProperty("url").GetString()!),
                (ap, bp.GetProperty("url").GetString()!), (av, bv.GetProperty("url").GetString()!) })
            { await Empty404(denied.Item1, denied.Item2); await Denied(denied.Item1, denied.Item2); }
            var baseUrl = boot.GetProperty("loopbackBaseUrl").GetString()!;
            foreach (var path in new[] { "provision", "issue", "tokens", "revoke", "shutdown" })
                await Empty404(av, baseUrl + "api/v1/agents/visual/" + path + "?workspaceId=workspace-A", HttpMethod.Post);
            await Empty404(av, av.GetProperty("url").GetString()! + "&token=not-a-real-secret");
            await Empty404(av, av.GetProperty("url").GetString()! + "&workspaceId=workspace-B");
            await Denied(ap, authorization: "Bearer " + new string('0', 64));
            using var response = await Http(ap, baseUrl + "api/v1/agents/visual/sessions?workspaceId=workspace-A");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var tab = json.RootElement.GetProperty("tabs")[0]; Check.That(!tab.GetProperty("capture").GetProperty("allowed").GetBoolean(), "REST cannot authorize capture");
            Check.Equal(a.GetProperty("binding").GetProperty("runId").GetString()!, tab.GetProperty("runId").GetString()!, "one CORE/WS identity");
            await host.Command("shutdown"); await host.WaitExit(0);
        });
        yield return ("wrong_hello_legacy_replay_do_not_consume_valid_lease", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")]); var lease = boot.GetProperty("leases")[0];
            var producer = lease.GetProperty("producer"); var hello = producer.GetProperty("hello");
            foreach (var changed in new[] { "token", "leaseId", "generation", "browserEpoch", "targetId", "coreServerGeneration" })
            {
                await using var rejected = await Connect(producer);
                var map = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(hello.GetRawText())!;
                map[changed] = JsonSerializer.SerializeToElement(changed == "generation" ? (object)2 : "wrong");
                await rejected.Json(map); await rejected.ClosedWithoutBinary();
            }
            await using (var legacy = await Connect(producer))
            { await legacy.Json(new { op = "hello", token = hello.GetProperty("token").GetString(), runId = hello.GetProperty("runId").GetString(),
                browserEpoch = hello.GetProperty("browserEpoch").GetString(), targetId = hello.GetProperty("targetId").GetString() }); await legacy.ClosedWithoutBinary(); }
            await using var p = await RuntimeProducer.Connect(lease);
            await using (var replay = await Connect(producer)) { await replay.Json(hello); await replay.ClosedWithoutBinary(); }
            await using var v = await Connect(lease.GetProperty("viewer")); await Transfer(p, v, SyntheticJpeg.Colors[0], 1);
            await host.Command("shutdown"); await host.WaitExit(0);
        });
        yield return ("allow_synthetic_false_requested_true_stays_denied", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A", false)]); var lease = boot.GetProperty("leases")[0];
            await using var p = await RuntimeProducer.Connect(lease);
            var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(State(lease, true, true, true, true).GetRawText())!;
            state["captureRequested"] = JsonSerializer.SerializeToElement(true); await p.Json(state); await p.Peer.Control("observed");
            await Denied(lease.GetProperty("viewer")); await p.Peer.NoMessage();
            var status = Find(await host.Inspect(), "A"); Check.That(!status.GetProperty("syntheticFixtureFramesAllowed").GetBoolean() &&
                !status.GetProperty("coreCaptureAllowed").GetBoolean() && status.GetProperty("sentFrames").GetInt64() == 0, "requested never grants authority");
            await host.Command("shutdown"); await host.WaitExit(0);
        });
        yield return ("producer_heartbeat_timeout_real_b_survives", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A"), Spec("B")], heartbeat: 600);
            var a = boot.GetProperty("leases")[0]; var b = boot.GetProperty("leases")[1];
            await using var pa = await RuntimeProducer.Connect(a, heartbeat: false); await using var pb = await RuntimeProducer.Connect(b);
            await using var va = await Connect(a.GetProperty("viewer")); await using var vb = await Connect(b.GetProperty("viewer"));
            await va.RevokedWithoutBinary(); var lost = await UntilStatus(host, "A", r => r.GetProperty("coreStatus").GetString() == "Crashed");
            Check.Equal("WorkerGone", lost.GetProperty("coreReason").GetString()!, "actual heartbeat crash CORE");
            await Transfer(pb, vb, SyntheticJpeg.Colors[1], 1); await host.Command("shutdown"); await host.WaitExit(0);
        });
        yield return ("heartbeat_no_ack_replay_fails_closed", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")]); var lease = boot.GetProperty("leases")[0];
            await using var p = await RuntimeProducer.Connect(lease, heartbeat: false); await using var v = await Connect(lease.GetProperty("viewer"));
            await p.Json(new { op = "heartbeat", sequence = 1 }); await p.Peer.NoMessage();
            await p.Json(new { op = "heartbeat", sequence = 1 }); await v.RevokedWithoutBinary();
            await UntilStatus(host, "A", r => !r.GetProperty("live").GetBoolean()); await host.Command("shutdown"); await host.WaitExit(0);
        });
        yield return ("absolute_lease_not_renewed_by_ws_or_control_heartbeat", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")], ttl: 2000); var lease = boot.GetProperty("leases")[0];
            await using var p = await RuntimeProducer.Connect(lease); await using var v = await Connect(lease.GetProperty("viewer"));
            await Transfer(p, v, SyntheticJpeg.Colors[0], 1);
            for (var i = 0; i < 3; i++) { await Task.Delay(250); Check.Equal("pong", FixtureInteropWave9Child.Event(await host.Command("ping")), "parent heartbeat"); }
            var stopped = await host.Next(); Check.Equal("stopped", FixtureInteropWave9Child.Event(stopped), "autonomous lease stop");
            Check.Equal("LEASE_EXPIRED", stopped.GetProperty("reason").GetString()!, "absolute lease bounded");
            await v.RevokedWithoutBinary(); await host.WaitExit(0);
        });
        yield return ("control_parent_idle_timeout_retires_even_live_ws_heartbeat", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")]); var lease = boot.GetProperty("leases")[0];
            await using var p = await RuntimeProducer.Connect(lease); await using var v = await Connect(lease.GetProperty("viewer"));
            await Task.Delay(2500); // deliberately no parent command; producer heartbeat continues independently
            await v.RevokedWithoutBinary(); var stopped = await host.Next();
            Check.Equal("CONTROL_TIMEOUT", stopped.GetProperty("reason").GetString()!, "private parent lease independent of WS"); await host.WaitExit(0);
        });
        yield return ("stdin_eof_gracefully_revokes_host_and_owned_listener", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")]); var lease = boot.GetProperty("leases")[0];
            await using var p = await RuntimeProducer.Connect(lease); await using var v = await Connect(lease.GetProperty("viewer"));
            await Transfer(p, v, SyntheticJpeg.Colors[0], 1); host.Eof();
            var stopped = await host.Next(); Check.Equal("EOF", stopped.GetProperty("reason").GetString()!, "EOF terminal");
            await v.RevokedWithoutBinary(); await host.WaitExit(0);
        });
        foreach (var invalid in new[] { "version", "duplicate", "unknown", "oversize", "prefixed-guid", "duplicate-slot", "ttl" })
            yield return ("invalid_init_" + invalid + "_no_listener_or_secret", async () => {
                await using var host = await FixtureInteropWave9Child.Start(); var spec = Spec("A");
                var start = JsonSerializer.Serialize(new { schema = Protocol.Schema, op = "start", id = "first", leaseTtlMs = 30000, heartbeatTimeoutMs = 5000, runs = new[] { spec } });
                start = invalid switch {
                    "version" => start.Replace(Protocol.Schema, "wrong/v2"), "duplicate" => start.Replace("\"op\":\"start\"", "\"op\":\"start\",\"op\":\"start\""),
                    "unknown" => start[..^1] + ",\"token\":\"must-never-echo\"}", "oversize" => new string('x', Protocol.MaxLine + 1),
                    "prefixed-guid" => start.Replace(spec.runId, "p0-" + spec.runId),
                    "duplicate-slot" => JsonSerializer.Serialize(new { schema = Protocol.Schema, op = "start", id = "first", leaseTtlMs = 30000, heartbeatTimeoutMs = 5000, runs = new[] { spec, spec } }),
                    _ => start.Replace("30000", "120001") };
                await host.Raw(start); var error = await host.Next(); Check.Equal("error", FixtureInteropWave9Child.Event(error), "terminal sanitized error");
                Check.Equal("INVALID_INPUT", error.GetProperty("code").GetString()!, "no input dump");
                var stopped = await host.Next(); Check.That(stopped.GetProperty("listenerClosed").GetBoolean(), "no listener leaked");
                Check.Equal(0, stopped.GetProperty("runs").GetArrayLength(), "no provisioning from invalid init"); await host.WaitExit(1);
            });
        yield return ("invalid_command_secret_not_echoed_repeated_id_terminal", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")]);
            var secret = boot.GetProperty("leases")[0].GetProperty("producer").GetProperty("hello").GetProperty("token").GetString();
            await host.Raw(JsonSerializer.Serialize(new { schema = Protocol.Schema, op = "inspect", id = "r1", token = secret }));
            var error = await host.Next(); Check.Equal("error", FixtureInteropWave9Child.Event(error), "duplicate id/extra field terminal");
            await host.Next(); await host.WaitExit(1);
        });
        yield return ("credential_misplaced_as_request_id_not_echoed", async () => {
            await using var host = await FixtureInteropWave9Child.Start(); var boot = await host.Provision([Spec("A")]);
            var secret = boot.GetProperty("leases")[0].GetProperty("producer").GetProperty("hello").GetProperty("token").GetString();
            await host.Raw(JsonSerializer.Serialize(new { schema = Protocol.Schema, op = "inspect", id = secret }));
            var error = await host.Next(); Check.Equal("error", FixtureInteropWave9Child.Event(error), "misplaced credential denied");
            Check.Equal(JsonValueKind.Null, error.GetProperty("id").ValueKind, "secret never echoed as id"); await host.Next(); await host.WaitExit(1);
        });
        yield return ("default_cli_is_inert_exit2", async () => {
            await using var child = await FixtureInteropWave9Child.Start([]); await child.WaitExit(2);
        });
    }

    private static JsonElement State(JsonElement lease, bool ready, bool visible, bool focused, bool composited)
    {
        var map = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(lease.GetProperty("state").GetRawText())!;
        foreach (var pair in new[] { ("ready", ready), ("visible", visible), ("focused", focused), ("composited", composited) })
            map[pair.Item1] = JsonSerializer.SerializeToElement(pair.Item2);
        return JsonSerializer.SerializeToElement(map);
    }
    private static JsonElement Find(JsonElement status, string slot) => status.GetProperty("runs").EnumerateArray().Single(r => r.GetProperty("slot").GetString() == slot);
    private static async Task<JsonElement> UntilStatus(FixtureInteropWave9Child host, string slot, Func<JsonElement, bool> condition)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed < TimeSpan.FromSeconds(4)) { var run = Find(await host.Inspect(), slot); if (condition(run)) return run; await Task.Delay(20); }
        throw new InvalidOperationException("sanitized status condition timed out");
    }
    private static async Task Denied(JsonElement credential, string? url = null, string? authorization = null)
    {
        try { await using var unexpected = await Connect(credential, url, authorization); }
        catch (WebSocketException) { return; }
        throw new InvalidOperationException("denied WS unexpectedly opened");
    }
    private static async Task<HttpResponseMessage> Http(JsonElement credential, string url, HttpMethod? method = null)
    {
        var uri = new UriBuilder(url) { Scheme = "http" }.Uri;
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false });
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        request.Headers.Authorization = AuthenticationHeaderValue.Parse(credential.GetProperty("authorization").GetString()!);
        return await client.SendAsync(request);
    }
    private static async Task Empty404(JsonElement credential, string url, HttpMethod? method = null)
    {
        using var response = await Http(credential, url, method); Check.Equal(HttpStatusCode.NotFound, response.StatusCode, "scope/role/issuance deny");
        Check.Equal(0, (await response.Content.ReadAsByteArrayAsync()).Length, "no leak body"); Check.That(response.Headers.CacheControl?.NoStore == true, "no-store deny");
    }

    internal sealed record SpecData(string slot, string ownerUserId, string workspaceId, string runId,
        string browserEpoch, string targetId, string browserContextId, bool allowSyntheticFrames);
    internal static SpecData Spec(string slot, bool allow = true) => new(slot, "fixture-" + slot, "workspace-" + slot,
        Guid.NewGuid().ToString("D"), "epoch-" + Guid.NewGuid().ToString("N"), "target-" + Guid.NewGuid().ToString("N"),
        "context-" + Guid.NewGuid().ToString("N"), allow);
    internal static async Task<SocketPeer> Connect(JsonElement credential, string? url = null, string? authorization = null)
    {
        var socket = new ClientWebSocket(); socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", authorization ?? credential.GetProperty("authorization").GetString()!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await socket.ConnectAsync(new Uri(url ?? credential.GetProperty("url").GetString()!), timeout.Token); }
        catch { socket.Dispose(); throw; }
        return new SocketPeer(socket);
    }
    private static async Task Transfer(RuntimeProducer producer, SocketPeer viewer, uint color, uint sequence)
    {
        await viewer.Json(new { op = "want", n = 1 }); await producer.Peer.Control("want");
        var frame = SyntheticJpeg.Make(color, sequence); await producer.Frame(frame);
        var message = await viewer.Next(); Check.Equal(WebSocketMessageType.Binary, message.Type, "real WS viewer binary");
        Check.That(message.Bytes.SequenceEqual(frame), "byte-exact broker frame"); SyntheticJpeg.Validate(message.Bytes, color, sequence);
        await producer.Peer.Control("stop");
    }
}

internal sealed class RuntimeProducer : IAsyncDisposable
{
    internal readonly SocketPeer Peer;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _heartbeat;
    private readonly int _interval;
    private RuntimeProducer(SocketPeer peer, bool heartbeat, int interval) { Peer = peer; _interval = interval; _heartbeat = heartbeat ? Beat() : Task.CompletedTask; }
    internal static async Task<RuntimeProducer> Connect(JsonElement lease, bool heartbeat = true, bool eligible = true, int interval = 80, bool observe = true)
    {
        var peer = await FixtureInteropWave9Tests.Connect(lease.GetProperty("producer"));
        try
        {
            await peer.Json(lease.GetProperty("producer").GetProperty("hello"));
            await peer.Control("accepted");
            var p = new RuntimeProducer(peer, heartbeat, interval);
            if (!observe) return p;
            var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(lease.GetProperty("state").GetRawText())!;
            foreach (var flag in new[] { "ready", "visible", "focused", "composited" }) state[flag] = JsonSerializer.SerializeToElement(eligible);
            await p.Json(state); await peer.Control("observed");
            return p;
        }
        catch { await peer.DisposeAsync(); throw; }
    }
    private async Task Beat()
    {
        long n = 0;
        try { while (!_stop.IsCancellationRequested) { await Task.Delay(_interval, _stop.Token); await Json(new { op = "heartbeat", sequence = ++n }); } }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
    }
    internal async Task Json(object value) { await _send.WaitAsync(); try { await Peer.Json(value); } finally { _send.Release(); } }
    internal async Task Frame(byte[] frame) { await _send.WaitAsync(); try { await Peer.Frame(frame); } finally { _send.Release(); } }
    public async ValueTask DisposeAsync() { _stop.Cancel(); await _heartbeat; await Peer.DisposeAsync(); _stop.Dispose(); _send.Dispose(); }
}
