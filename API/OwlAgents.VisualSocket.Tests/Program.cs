using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using static OwlAgents.VisualSocket.Tests.SocketFixture;

namespace OwlAgents.VisualSocket.Tests;

internal static class Program
{
    private static readonly List<object> Results = [];
    private static int _failed;
    private static void Check(bool condition, string code = "assertion")
    { if (!condition) throw new InvalidOperationException(code); }
    private static async Task Test(string name, Func<Task> body)
    {
        Console.WriteLine("RUN " + name);
        try { await body(); Results.Add(new { name, status = "PASS" }); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { _failed++; Results.Add(new { name, status = "FAIL", error = ex.ToString() }); Console.WriteLine("FAIL " + name + " " + ex); }
    }
    private static async Task Closed(WebSocket socket)
    {
        var message = await Receive(socket);
        if (message.Type == WebSocketMessageType.Text)
        {
            using var json = JsonDocument.Parse(message.Bytes);
            Check(json.RootElement.GetProperty("streamState").GetString() == "DENIED_CAPTURE");
            message = await Receive(socket);
        }
        Check(message.Type == WebSocketMessageType.Close, "expected close");
    }
    private static async Task Want(WebSocket producer)
    {
        while (true)
        {
            var message = await Receive(producer);
            Check(message.Type == WebSocketMessageType.Text);
            using var json = JsonDocument.Parse(message.Bytes);
            if (json.RootElement.GetProperty("op").GetString() == "want")
            {
                Check(json.RootElement.GetProperty("n").GetInt32() == 1);
                return;
            }
        }
    }
    private static Task Frame(WebSocket producer, uint seq) => producer.SendAsync(new ArraySegment<byte>(Vector(seq)),
        WebSocketMessageType.Binary, true, CancellationToken.None);

    // Deliberately structural JPEG, not a screenshot or pixel/codec acceptance claim.
    internal static byte[] Vector(uint seq = 1)
    {
        byte[] jpeg = [255,216,255,192,0,17,8,0,1,0,1,3,1,17,0,2,17,0,3,17,0,255,218,0,2,1,255,217];
        var bytes = new byte[26 + jpeg.Length];
        bytes[0] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(6), 1.5f);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(10), seq);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(14), 1792922400000UL);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(22), (uint)jpeg.Length);
        jpeg.CopyTo(bytes, 26);
        return bytes;
    }

    public static async Task<int> Main(string[] args)
    {
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (args.Length != 1 || !Path.GetFullPath(args[0]).StartsWith(temp, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Expected report path strictly under TEMP.");
        var focus = new FocusProbe();
        await Test("broker disabled by default and permission cannot provision", () =>
        {
            var b = new SyntheticVisualSocketBroker();
            Check(!b.Enabled);
            try { b.Provision(Identity(), TimeSpan.FromSeconds(10)); throw new Exception("unexpected provision"); }
            catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
        foreach (var (environment, enabled, map) in new[] {
            ("Production", true, true), ("Development", true, true), (VisualSocketEndpoints.SyntheticEnvironment, false, true),
            (VisualSocketEndpoints.SyntheticEnvironment, true, false) })
        await Test($"routes absent env={environment} enabled={enabled} map={map}", async () =>
        {
            await using var f = await SocketFixture.Start(map, enabled, environment);
            using var response = await f.Http.GetAsync("/api/v1/agents/visual/ingest");
            Check(response.StatusCode == HttpStatusCode.NotFound);
        });
        foreach (var principal in new string?[] { null, "invalid" })
        await Test("policy rejects missing/invalid credential " + principal, async () =>
        {
            await using var f = await SocketFixture.Start();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/ingest");
            if (principal is not null) request.Headers.Authorization = new("Bearer", principal);
            using var response = await f.Http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.Unauthorized);
        });
        await Test("visual scope denies anonymous loopback even when the generic policy permits it", async () =>
        {
            await using var f = await SocketFixture.Start(loopback: true);
            using var anonymous = await f.Http.GetAsync("/api/v1/agents/visual/ingest?workspaceId=project-A");
            Check(anonymous.StatusCode == HttpStatusCode.NotFound);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/ingest");
            request.Headers.Authorization = new("Bearer", "invalid");
            using var response = await f.Http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.Unauthorized);
        });
        foreach (var selector in new[] { "project-C", "PROJECT-A", "project-A&workspaceId=project-B", "", "project-A&token=secret", "project-A&ownerUserId=bob" })
        await Test("selector fail closed " + selector, async () =>
        {
            await using var f = await SocketFixture.Start();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/ingest?workspaceId=" + selector);
            request.Headers.Authorization = new("Bearer", "alice");
            using var response = await f.Http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.NotFound);
        });
        foreach (var malformed in new[] { "p0-prefix", "uppercase", "epoch-empty", "target-url", "owner-path" })
        await Test("canonical identity rejects " + malformed, async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity() with { RunId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa" };
            id = malformed switch {
                "p0-prefix" => id with { RunId = "p0-" + id.RunId }, "uppercase" => id with { RunId = id.RunId.ToUpperInvariant() },
                "epoch-empty" => id with { BrowserEpoch = "" }, "target-url" => id with { TargetId = "https://invalid/" },
                _ => id with { OwnerUserId = "owner:path" } };
            try { f.Provision(id); throw new Exception("accepted malformed identity"); }
            catch (InvalidOperationException) { }
        });
        foreach (var bad in new[] { "token", "epoch", "target", "run", "foreign-owner", "foreign-workspace", "duplicate-json", "extra-property" })
        await Test("hello binding rejects " + bad, async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity(); var token = f.Provision(id);
            var ws = await f.Connect("ingest?workspaceId=" + (bad == "foreign-workspace" ? "project-B" : "project-A"), bad == "foreign-owner" ? "bob" : "alice");
            var hello = new { op = "hello", token = bad == "token" ? new string('0',64) : token,
                runId = bad == "run" ? Guid.NewGuid().ToString("D") : id.RunId,
                browserEpoch = bad == "epoch" ? "other-epoch" : id.BrowserEpoch,
                targetId = bad == "target" ? "other-target" : id.TargetId };
            var text = JsonSerializer.Serialize(hello);
            if (bad == "duplicate-json") text = text[..^1] + ",\"token\":\"" + token + "\"}";
            if (bad == "extra-property") text = text[..^1] + ",\"ownerUserId\":\"alice\"}";
            await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, CancellationToken.None);
            await Closed(ws);
            Check(!f.Broker.Counters(id.RunId).ProducerAttached);
            Check(!JsonSerializer.Serialize(f.Broker.AuditSnapshot()).Contains(token));
        });
        await Test("single-use token atomic race admits exactly one producer", async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity(); var token = f.Provision(id);
            var a = await f.Connect("ingest"); var b = await f.Connect("ingest");
            var hello = new { op = "hello", token, runId = id.RunId, browserEpoch = id.BrowserEpoch, targetId = id.TargetId };
            await Task.WhenAll(Send(a, hello), Send(b, hello));
            await Until(() => f.Broker.AuditSnapshot().Count(x => x.Code.StartsWith("HELLO_")) == 2);
            Check(f.Broker.AuditSnapshot().Count(x => x.Code == "HELLO_ACCEPTED") == 1);
            Check(f.Broker.AuditSnapshot().Count(x => x.Code == "HELLO_DENIED") == 1);
        });
        await Test("expired token and expired live run close without adoption", async () =>
        {
            var clock = new FixtureClock();
            await using var f = await SocketFixture.Start(time: clock);
            var expired = Identity(); var token = f.Provision(expired);
            clock.Advance(TimeSpan.FromMinutes(2));
            var ws = await f.Producer(expired, token, ready: false);
            await Closed(ws);
            var live = Identity(); var p = await f.Producer(live, f.Provision(live));
            clock.Advance(TimeSpan.FromMinutes(2));
            await Closed(p);
            await Until(() => !f.Broker.Counters(live.RunId).ProducerAttached);
        });
        await Test("producer cannot self-grant capture and no-viewer frames blocked", async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity(); var p = await f.Producer(id, f.Provision(id));
            await Frame(p, 1);
            await Until(() => f.Broker.Counters(id.RunId).Dropped == 1);
            Check(f.Broker.Counters(id.RunId).Accepted == 0);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/tabs/" + id.TabId + "/frames");
            request.Headers.Authorization = new("Bearer", "alice");
            using var response = await f.Http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.NotFound);
            await Send(p, new { op = "state", status = "Running", ready = true, visible = true, focused = true, composited = true, captureAllowed = true });
            await Closed(p);
        });
        foreach (var permission in new[] { new VisualSocketPermission(false,true,true), new(true,false,true), new(true,true,false) })
        await Test("each host permission required " + permission, async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity(); await f.Producer(id, f.Provision(id)); f.Broker.SetPermission(id, permission);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/tabs/" + id.TabId + "/frames");
            request.Headers.Authorization = new("Bearer", "alice");
            using var response = await f.Http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.NotFound);
        });
        await Test("owner/workspace alien frames indistinguishable from missing 404", async () =>
        {
            await using var f = await SocketFixture.Start();
            var (id, _, _) = await f.Ready();
            foreach (var (tab, owner, workspace) in new[] { (id.TabId,"bob","project-A"), (id.TabId,"alice","project-B"), (new string('a',24),"alice","project-A"), (id.TabId.ToUpperInvariant(),"alice","project-A") })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/agents/visual/tabs/{tab}/frames?workspaceId={workspace}");
                request.Headers.Authorization = new("Bearer",owner);
                using var response = await f.Http.SendAsync(request);
                Check(response.StatusCode == HttpStatusCode.NotFound);
                Check(response.Headers.CacheControl?.NoStore == true);
            }
        });
        await Test("no credit zero frames; bounded credit and exact fragmented v1 roundtrip", async () =>
        {
            await using var f = await SocketFixture.Start();
            var (id, p, v) = await f.Ready();
            await Frame(p, 1);
            await Until(() => f.Broker.Counters(id.RunId).Dropped == 1);
            Check(f.Broker.Counters(id.RunId).Sent == 0 && !f.Broker.Counters(id.RunId).CaptureDemand);
            var wantBytes = Encoding.UTF8.GetBytes("{\"op\":\"want\",\"n\":1}");
            await v.SendAsync(new ArraySegment<byte>(wantBytes,0,7), WebSocketMessageType.Text, false, CancellationToken.None);
            await v.SendAsync(new ArraySegment<byte>(wantBytes,7,wantBytes.Length-7), WebSocketMessageType.Text, true, CancellationToken.None);
            await Want(p);
            var frame = Vector(2);
            await p.SendAsync(new ArraySegment<byte>(frame,0,13), WebSocketMessageType.Binary, false, CancellationToken.None);
            await p.SendAsync(new ArraySegment<byte>(frame,13,frame.Length-13), WebSocketMessageType.Binary, true, CancellationToken.None);
            var received = await Receive(v);
            Check(received.Type == WebSocketMessageType.Binary && received.Bytes.SequenceEqual(frame));
            await Until(() => !f.Broker.Counters(id.RunId).CaptureDemand);
            await Frame(p, 3);
            await Until(() => f.Broker.Counters(id.RunId).Dropped == 2);
            Check(f.Broker.Counters(id.RunId).Sent == 1);
        });
        await Test("pause consumes no credit; resume alone does not request capture", async () =>
        {
            await using var f = await SocketFixture.Start();
            var (id,p,v) = await f.Ready();
            await Send(v, new {op="want",n=8}); await Want(p);
            await Send(v, new {op="pause"});
            await Until(() => !f.Broker.Counters(id.RunId).CaptureDemand);
            await Send(v, new {op="resume"}); await Task.Delay(50);
            Check(!f.Broker.Counters(id.RunId).CaptureDemand);
            await Send(v,new {op="want",n=1}); await Want(p); await Frame(p,1);
            Check((await Receive(v)).Type == WebSocketMessageType.Binary);
        });
        await Test("latest-wins bounded queue drops count and degradation flag", async () =>
        {
            await using var f = await SocketFixture.Start();
            var (id,p,v) = await f.Ready();
            await Send(v,new {op="config",maxWidth=1280,maxHeight=720,maxFps=1});
            await Send(v,new {op="want",n=8});
            await Want(p); await Frame(p,1); await Receive(v);
            for (uint seq=2;seq<=4;seq++) { await Want(p); await Frame(p,seq); }
            await Until(() => f.Broker.Counters(id.RunId).Accepted == 4);
            var received = await Receive(v);
            Check(BinaryPrimitives.ReadUInt32BigEndian(received.Bytes.AsSpan(10)) == 4);
            Check((received.Bytes[1] & 8) != 0 && f.Broker.Counters(id.RunId).Dropped >= 2);
        });
        await Test("last viewer release emits stop, not browser close, other viewer remains", async () =>
        {
            await using var f = await SocketFixture.Start();
            var (id,p,v) = await f.Ready();
            var second = await f.Connect("tabs/"+id.TabId+"/frames");
            await Send(v,new {op="want",n=1}); await Send(second,new {op="want",n=1}); await Want(p);
            await v.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",CancellationToken.None);
            await Until(() => f.Broker.Counters(id.RunId).Viewers == 1);
            Check(f.Broker.Counters(id.RunId).CaptureDemand);
            await second.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",CancellationToken.None);
            await Until(() => f.Broker.Counters(id.RunId).Viewers == 0);
            while (true)
            {
                var message = await Receive(p); using var json = JsonDocument.Parse(message.Bytes);
                if (json.RootElement.GetProperty("op").GetString() == "stop") break;
            }
            Check(f.Broker.Counters(id.RunId).ProducerAttached && !f.Broker.Counters(id.RunId).CaptureDemand);
            Check(f.Broker.AuditSnapshot().Any(a=>a.Code=="LAST_VIEWER_RELEASED"));
        });
        foreach (var revocation in new[] { "permission", "capture", "run-state", "workspace-grant", "feature", "producer", "TwoFactor", "Unknown", "Blocked", "Preserved", "Closed" })
        await Test("active revocation clears frames and releases viewer " + revocation, async () =>
        {
            await using var f = await SocketFixture.Start(); var (id,p,v)=await f.Ready();
            await Send(v,new {op="want",n=1}); await Want(p);
            switch(revocation)
            {
                case "permission": f.Broker.SetPermission(id,new(false,true,true)); break;
                case "capture": f.Broker.SetPermission(id,new(true,false,true)); break;
                case "run-state": f.Broker.SetPermission(id,new(true,true,false)); break;
                case "workspace-grant": f.Config["Visual:Workspaces:project-A:Owners:0"]="revoked"; break;
                case "feature": f.Config["Visual:Enabled"]="false"; break;
                case "producer": await p.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",CancellationToken.None); break;
                default: await State(p,revocation); break;
            }
            await Closed(v);
            await Until(()=>f.Broker.Counters(id.RunId).Viewers==0);
            Check(f.Broker.Counters(id.RunId).Sent==0);
        });
        foreach(var invalid in new[] { "credit-zero", "credit-overflow", "credit-fraction", "unknown-op", "config-size", "duplicate-key", "oversize", "binary", "extra-owner" })
        await Test("viewer malformed control closes " + invalid, async()=>
        {
            await using var f=await SocketFixture.Start(); var (id,_,v)=await f.Ready();
            var raw=invalid switch {
                "credit-zero"=>"{\"op\":\"want\",\"n\":0}", "credit-overflow"=>"{\"op\":\"want\",\"n\":2147483648}",
                "credit-fraction"=>"{\"op\":\"want\",\"n\":1.5}", "unknown-op"=>"{\"op\":\"activate\"}",
                "config-size"=>"{\"op\":\"config\",\"maxWidth\":1281,\"maxHeight\":720,\"maxFps\":10}",
                "duplicate-key"=>"{\"op\":\"want\",\"n\":1,\"n\":2}", "oversize"=>new string(' ',4097),
                "extra-owner"=>"{\"op\":\"want\",\"n\":1,\"ownerUserId\":\"bob\"}", _=>"{}" };
            await v.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(raw)),invalid=="binary"?WebSocketMessageType.Binary:WebSocketMessageType.Text,true,CancellationToken.None);
            await Closed(v); await Until(()=>f.Broker.Counters(id.RunId).Viewers==0);
        });
        foreach(var invalid in new[] {"version","flags","width","scale","seq-zero","timestamp","length","jpeg","jpeg-dimensions","metadata","truncated","replay"})
        await Test("producer rejects malformed frame " + invalid,async()=>
        {
            await using var f=await SocketFixture.Start();var (id,p,v)=await f.Ready();
            await Send(v,new {op="want",n=2});await Want(p);
            var frame=Vector();
            switch(invalid)
            {
                case "version":frame[0]=2;break;case "flags":frame[1]=128;break;
                case "width":BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2),1281);break;
                case "scale":BinaryPrimitives.WriteSingleBigEndian(frame.AsSpan(6),float.NaN);break;
                case "seq-zero":BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(10),0);break;
                case "timestamp":BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(14),9007199254740992UL);break;
                case "length":frame[25]++;break;case "jpeg":frame[^1]=0;break;
                case "jpeg-dimensions":frame[35]=2;break;case "metadata":frame[29]=224;break;
                case "truncated":frame=frame[..^2];break;
                case "replay":await Frame(p,1);await Receive(v);await Want(p);break;
            }
            await p.SendAsync(new ArraySegment<byte>(frame),WebSocketMessageType.Binary,true,CancellationToken.None);
            await Closed(p);await Closed(v);await Until(()=>!f.Broker.Counters(id.RunId).ProducerAttached);
        });
        await Test("two workspaces independent run/epoch/target streams and tokens",async()=>
        {
            await using var f=await SocketFixture.Start();var (a,pa,va)=await f.Ready();
            var b=Identity(workspace:"project-B");var pb=await f.Producer(b,f.Provision(b));f.Broker.SetPermission(b,new(true,true,true));
            var vb=await f.Connect("tabs/"+b.TabId+"/frames?workspaceId=project-B");
            Check(a.TabId!=b.TabId);
            await Send(va,new {op="want",n=1});await Send(vb,new {op="want",n=1});
            await Want(pa);await Want(pb);await Frame(pa,41);await Frame(pb,97);
            Check(BinaryPrimitives.ReadUInt32BigEndian((await Receive(va)).Bytes.AsSpan(10))==41);
            Check(BinaryPrimitives.ReadUInt32BigEndian((await Receive(vb)).Bytes.AsSpan(10))==97);
        });
        await Test("bounded runs, viewers and audit; no reprovision same epoch",async()=>
        {
            var broker=new SyntheticVisualSocketBroker(new(){EnableSyntheticTransport=true,MaxRuns=1});var id=Identity();
            broker.Provision(id,TimeSpan.FromSeconds(30));
            try{broker.Provision(Identity(),TimeSpan.FromSeconds(30));throw new Exception("capacity not enforced");}catch(InvalidOperationException){}
            for(var i=0;i<600;i++)broker.SetPermission(id,new());
            Check(broker.AuditSnapshot().Length==512);
            await using var f=await SocketFixture.Start();var (run,_,_)=await f.Ready();
            for(var i=0;i<3;i++)await f.Connect("tabs/"+run.TabId+"/frames");
            using var request=new HttpRequestMessage(HttpMethod.Get,"/api/v1/agents/visual/tabs/"+run.TabId+"/frames");request.Headers.Authorization=new("Bearer","alice");
            using var response=await f.Http.SendAsync(request);Check(response.StatusCode==HttpStatusCode.NotFound);
        });
        foreach (var guard in new[] { "remote-peer", "browser-origin", "broker-disabled", "visual-disabled", "grant-case" })
        await Test("independent host safety guard " + guard, async () =>
        {
            await using var f = await SocketFixture.Start(remote: guard == "remote-peer", brokerEnabled: guard != "broker-disabled");
            if (guard == "visual-disabled") f.Config["Visual:Enabled"] = "false";
            if (guard == "grant-case") f.Config["Visual:Workspaces:project-A:Owners:0"] = "ALICE";
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/ingest");
            request.Headers.Authorization = new("Bearer", "alice");
            request.Headers.Add("X-Forwarded-For", "127.0.0.1");
            if (guard == "browser-origin") request.Headers.Add("Origin", "https://example.invalid");
            using var response = await f.Http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.NotFound);
        });
        foreach (var missing in new[] { "ready", "visible", "focused", "composited" })
        await Test("worker observation requires " + missing, async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity(); var p = await f.Producer(id, f.Provision(id), ready: false);
            await Send(p, new { op = "state", status = "Running", ready = missing != "ready", visible = missing != "visible",
                focused = missing != "focused", composited = missing != "composited" });
            await Until(() => f.Broker.AuditSnapshot().Any(a => a.Code == "STATE_BLOCKED"));
            f.Broker.SetPermission(id, new(true, true, true));
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents/visual/tabs/" + id.TabId + "/frames");
            request.Headers.Authorization = new("Bearer", "alice");
            using var response = await f.Http.SendAsync(request);
            Check(response.StatusCode == HttpStatusCode.NotFound);
        });
        await Test("handshake deadline closes idle unaffiliated socket", async () =>
        {
            await using var f = await SocketFixture.Start();
            var socket = await f.Connect("ingest");
            Check((await Receive(socket, 5)).Type == WebSocketMessageType.Close);
            Check(f.Broker.AuditSnapshot().Length == 0);
        });
        await Test("disconnected token cannot reconnect and run or epoch cannot be reused", async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity(); var token = f.Provision(id); var p = await f.Producer(id, token);
            await p.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            await Until(() => !f.Broker.Counters(id.RunId).ProducerAttached);
            await Closed(await f.Producer(id, token, ready: false));
            foreach (var replacement in new[] { id with { BrowserEpoch = "new-epoch" }, id with { RunId = Guid.NewGuid().ToString("D") } })
            {
                try { f.Provision(replacement); throw new Exception("adopted old identity"); }
                catch (InvalidOperationException) { }
            }
        });
        await Test("journal vocabulary bounded and never accepts raw content", async () =>
        {
            await using var f = await SocketFixture.Start();
            var id = Identity(); var p = await f.Producer(id, f.Provision(id));
            await Send(p, new { op = "journal", code = "FIXTURE_READY" });
            await Until(() => f.Broker.AuditSnapshot().Any(a => a.Code == "FIXTURE_READY"));
            const string secret = "https://example.invalid/?credential=not-a-real-secret";
            await Send(p, new { op = "journal", code = secret });
            await Closed(p);
            Check(!JsonSerializer.Serialize(f.Broker.AuditSnapshot()).Contains(secret));
        });
        await Test("STALE state text preserves credit and recovers with next frame", async () =>
        {
            var clock = new FixtureClock(); await using var f = await SocketFixture.Start(time: clock);
            var (id,p,v) = await f.Ready();
            await Send(v, new { op = "want", n = 1 }); await Want(p);
            clock.Advance(TimeSpan.FromSeconds(4));
            var stale = await Receive(v); Check(stale.Type == WebSocketMessageType.Text);
            using var json = JsonDocument.Parse(stale.Bytes);
            Check(json.RootElement.GetProperty("streamState").GetString() == "STALE");
            Check(json.RootElement.GetProperty("reason").GetString() == "NO_FRAMES_3S");
            await Frame(p, 1); Check((await Receive(v)).Type == WebSocketMessageType.Binary);
            Check(f.Broker.Counters(id.RunId).Sent == 1);
        });
        await Test("application shutdown cancels producer and viewer and releases demand", async () =>
        {
            await using var f = await SocketFixture.Start(); var (id,p,v) = await f.Ready();
            await Send(v, new { op = "want", n = 1 }); await Want(p);
            await f.App.StopAsync();
            await Closed(p); await Closed(v);
            await Until(() => f.Broker.Counters(id.RunId).Viewers == 0 && !f.Broker.Counters(id.RunId).ProducerAttached);
        });
        var focusResult = await focus.Finish();
        var summary=new {scope="LIVE_SYNTHETIC_IN_MEMORY_TESTSERVER_WS",p0="NO_GO",production="NO_GO",total=Results.Count,passed=Results.Count-_failed,failed=_failed,focus=focusResult,results=Results};
        await File.WriteAllTextAsync(args[0],JsonSerializer.Serialize(summary,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine($"SUMMARY total={Results.Count} passed={Results.Count-_failed} failed={_failed} P0=NO_GO");
        return _failed==0?0:1;
    }
}
