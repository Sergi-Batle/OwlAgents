# Wave9 private fixture host — interop contract v1

**Contract v1 implemented in the files of this prefix; private-process WS tests are executable.** No production service, HTTP issuance, browser launch or capture permission. P0/OS/DEMO **NO_GO**; **NO_GO_FOR_MUTATIONS** unchanged. This contract is for an authorized local parent process holding the child's **three redirected private pipes**, not an interactive terminal or a security boundary against a malicious same-user process.

## CLI (TEMP build, then spawn directly)

```powershell
# Creates only new TEMP artifacts and emits a sanitized build descriptor:
pwsh -NoProfile -File API/OwlAgents.VisualCoordinatorIngress.Tests/FixtureInteropWave9.Build.ps1 -Build
# The descriptor supplies hostDll. Parent launches, using argument arrays, NOT a shell/tee:
dotnet <hostDll> --host --fixture-only --private-stdio
# Self-tests, no Brave/Node/WinUI:
pwsh -NoProfile -File API/OwlAgents.VisualCoordinatorIngress.Tests/FixtureInteropWave9.Build.ps1 -Test
```

The host refuses to start unless stdin/stdout/stderr are redirected. **Never inherit, tee, persist or print raw child stdout.** It contains one credential-bearing bootstrap response. Only the private parent may parse it in memory and pass the minimal per-stream capability to its own authorized adapter. No tokens in argv, environment, files, querystrings or evidence logs. stderr is empty on normal operation; errors use fixed sanitized codes, never exception/input dumps.

All messages: **UTF-8 JSON Lines**, one JSON object per LF, schema exactly `owl.visual.fixture-interop/v1`, case-sensitive keys, no duplicate/unknown properties, input line ≤16384 characters. Only one command outstanding is necessary; correlate `id` (opaque 1–64 `[A-Za-z0-9_-]`) with the response. IDs must be unique per host; at most 1024 including start. IDs are nonsensitive correlation labels, never credentials; a recognized credential accidentally used as an id is rejected without echo. Machine-readable schema: `FixtureInteropWave9.protocol.schema.json` (Draft 2020-12). Every stdout object includes `schema,event,sequence,id,sessionId`; `sequence` strictly increases from 1. `id:null` denotes unsolicited lifecycle events.

### 1. Initial stdout (no listener or secret yet)

```json
{"schema":"owl.visual.fixture-interop/v1","event":"ready","sequence":1,"id":null,"sessionId":"<host GUID>","processId":123,"processCreatedUtc":"<ISO UTC>"}
```

Parent verifies PID + process creation time against the **original child handle**, never adopts/kills by PID. Send `start` within 15 s. Runtime must already have created only its NEW owned fixture targets, with approved HANDLE+FILETIME+JobObject lifecycle. The API host does not launch/inspect Brave or attest OS ownership.

### 2. stdin `start` (exact properties)

```json
{"schema":"owl.visual.fixture-interop/v1","op":"start","id":"start1","leaseTtlMs":35000,"heartbeatTimeoutMs":5000,"runs":[{"slot":"A","ownerUserId":"fixture-alice","workspaceId":"fixture-A","runId":"<runtime canonical lowercase GUID>","browserEpoch":"<runtime epoch>","targetId":"<owned target>","browserContextId":"<owned context>","allowSyntheticFrames":true}]}
```

`runs`: 1 or 2 entries. Each slot, run GUID, epoch and `(owner,workspace)` pair must be unique. Distinct workspace names differing only by casing are rejected before IConfiguration can merge them. Slot/owner/workspace/epoch/target/context: ASCII `[A-Za-z0-9_-]`, 1–96 characters (slot ≤32). `runId` must be canonical lowercase nonempty GUID: **never send diagnosticLabel `p0-…` or strip prefixes silently**. Current McpWeb runtime exposes `identity.runId` separately from its diagnostic label. The host uses that exact GUID in a single `CreateVisualRun` and host-only `ProvisionFixture`, generating worker/window/lease GUIDs and `generation=1` itself. No runId is issued independently by the broker. TTL is absolute, 1000–120000 ms; heartbeat timeout 250–5000 ms. The parent must additionally clip TTL below its runtime supervisor's **remaining** native deadline with cleanup margin (recommend ≥8 s); the 35000 ms example never extends an approved 40 s JobObject lifecycle. No renewal/reprovision command exists.

### 3. stdout `provisioned` — PRIVATE, CREDENTIAL-BEARING, ONCE

```json
{"schema":"owl.visual.fixture-interop/v1","event":"provisioned","sequence":2,"id":"start1","sessionId":"<host GUID>","sensitive":true,"loopbackBaseUrl":"http://127.0.0.1:<ephemeral>/","controlTimeoutMs":5000,"heartbeatTimeoutMs":5000,"leases":[{"slot":"A","expiresAt":"<ISO UTC>","binding":{"ownerUserId":"fixture-alice","workspaceId":"fixture-A","runId":"<same runtime GUID>","leaseId":"<host GUID>","generation":1,"browserEpoch":"<same epoch>","targetId":"<same target>","tabId":"<sha256(epoch+':'+target) first 24 lowercase hex>","browserContextId":"<same context>","coreServerGeneration":"<CORE instance GUID>"},"producer":{"url":"ws://127.0.0.1:<port>/api/v1/agents/visual/ingest?workspaceId=fixture-A","authorization":"Bearer <private random HTTP credential>","hello":{"op":"hello","token":"<private coordinator token>","ownerUserId":"fixture-alice","workspaceId":"fixture-A","runId":"<same runtime GUID>","leaseId":"<host GUID>","generation":1,"browserEpoch":"<same epoch>","targetId":"<same target>","tabId":"<hash>","browserContextId":"<same context>","coreServerGeneration":"<CORE instance GUID>"}},"viewer":{"url":"ws://127.0.0.1:<port>/api/v1/agents/visual/tabs/<hash>/frames?workspaceId=fixture-A","authorization":"Bearer <different private random HTTP credential>"},"state":{"op":"state","runId":"<same runtime GUID>","leaseId":"<host GUID>","generation":1,"browserEpoch":"<same epoch>","targetId":"<same target>","tabId":"<hash>","browserContextId":"<same context>","status":"Running","ready":false,"visible":false,"focused":false,"composited":false,"captureRequested":false}}]}
```

Use URLs **as issued**, only verified IPv4 loopback. Credentials are per slot **and role**; producer credentials cannot open viewer sockets or another scope, nor vice versa. Set HTTP `Authorization` header before WS upgrade; do NOT send `Origin`. Node must use a WS transport supporting explicit handshake headers; a page-origin WebSocket or a transport unable to set them is not an excuse to move credentials into the URL or relax auth. No anonymous/static alice/bob auth. HTTP credential is NOT the coordinator hello token. No endpoint issues either secret. Grant and producer hello both bind to the same CORE/broker identity.

## Exact WS contract consumed by the external adapter

1. Open producer URL with its header; immediately send **the issued `producer.hello` object verbatim** as first text message (≤4096 bytes, 3 s). Await `{"op":"accepted"}`. This is the actual producer-lease acceptance ACK, **not production capture authorization**.
2. Send the issued `state` template after replacing ONLY measured status/ready/visible/focused/composited/captureRequested. Do not fabricate focus/readiness/composition to obtain frames. Await `{"op":"observed","sequence":1}` (positive monotonic observation count, possibly coalesced). It confirms CORE commit, not capture permission. Both `accepted` and `observed` are valid control messages and must NOT be treated as protocol errors.
3. Send `{"op":"heartbeat","sequence":1}`, then strictly increasing positive Int64 at ≤1000 ms (or ≤timeout/3); JavaScript senders must stay within `Number.MAX_SAFE_INTEGER` (small counters suffice). **No heartbeat ACK.** Serialize sends with state/frame sends. It neither renews TTL nor supplies viewer credit. Replay/malformed/late heartbeat retires/closes fail-closed.
4. Viewer connects only after positive eligible state; otherwise 404. Send `{"op":"want","n":1}`. Exact other viewer controls: `{"op":"config","maxWidth":1280,"maxHeight":720,"maxFps":10}`, `{"op":"pause"}`, `{"op":"resume"}`, `{"op":"keyframe"}`. Viewer want `n` is 1–8 (total credit capped at 8), config caps width 1–1280, height 1–720, FPS 1–15. Producer receives `{"op":"want","n":1,"maxWidth":1280,"maxHeight":720,"maxFps":10}`; obey actual issued caps. `{"op":"stop","reason":"NO_CAPTURE_DEMAND"}` stops screencast; no implicit credit from ACK, heartbeat, config or resume.
5. Send at most one v1 binary JPEG per producer `want`. Unsolicited valid frames are **dropped** (not forwarded; sequence still advances). Invalid/old-sequence frame closes the producer. Codec gate forbids APP/COM metadata: strip it without changing pixels. Wire: 26-byte **big-endian** header, version u8@0=1; flags u8@1 low nibble; width u16@2; height u16@4; scale float32@6; seq u32@10 positive monotonic; timestampMs u64@14 ≤2^53−1; JPEG length u32@22; JPEG@26. Max JPEG 512 KiB; geometry 1–1280×1–720, finite scale 0.25–8. ACK CDP separately; WS send completion is NOT viewer delivery acknowledgment. No JPEG/screenshot/base64 may be persisted.
6. Viewer may receive STALE text `{"op":"state","streamState":"STALE","reason":"NO_FRAMES_3S"}`. Revocation terminal may be close/premature safe close, or DENIED_CAPTURE/CAPTURE_REVOKED text then close. Timeout/binary after the drained revocation boundary is NOT success. In-flight sends cannot be recalled.

Producer state status strings are exactly `Running`, `Idle`, `Blocked`, `TwoFactor`, `Preserved`, `Closed`; unknown/numeric/casing aliases fail closed. Only Running/Idle plus all positive observation gates can be stream-eligible. TwoFactor/Preserved/Closed cannot silently resume this lease. Machine schema roots: `#/$defs/command`, `#/$defs/event`, `#/$defs/producerWsText`, `#/$defs/producerWsControl`, `#/$defs/viewerWsText`, `#/$defs/viewerWsControl`. Binary framing is specified above, not JSON.

`captureRequested` never grants capture. CORE/REST remain `capture.allowed=false`, `mode=NONE`, `DENIED_CAPTURE`. Only the explicit host synthetic capability permits this fixture transport. This host makes no P0/DEMO/OS/WinUI/real-browser acceptance claim.

## Remaining stdin commands (exact shapes)

```json
{"schema":"owl.visual.fixture-interop/v1","op":"ping","id":"p1"}
{"schema":"owl.visual.fixture-interop/v1","op":"inspect","id":"i1"}
{"schema":"owl.visual.fixture-interop/v1","op":"revoke","id":"r1","slot":"A"}
{"schema":"owl.visual.fixture-interop/v1","op":"shutdown","id":"s1"}
```

- Parent must `ping`/send a valid command at least every 1 s; **control idle timeout 5 s** is independent of producer heartbeat and never extends absolute TTL. `pong` returns `remainingMs`.
- `inspect` ⇒ `event:status,runs:[…]`, **sanitized**: slot, binding GUIDs, CORE status, current `producerAccepted/observed`, ready/visible/focused, live, active request counts and broker accepted/dropped/sent/viewers/demand. These flags are host observations, not replacements for the client's actual ACK receipts. `producerAccepted` requires live CORE Open + actual active producer request; `observed` additionally uses the state-specific CORE route witness emitted only by this exclusive ingress writer (`dashboard`), never a mere CORE version bump. It is false after hello without state and once the lease is terminal. CORE lifecycle commits also bump tab versions: treating that alone as observed would be a false positive. `ProducerAttached` alone is only a reserved slot before hello.
- `revoke` ⇒ `event:revoked,slot,terminal:true,alreadyTerminal:<bool>,run:<sanitized status>`. Revoke is irreversible/idempotent and applies the ingress send barrier before response. It does **not** assert a graceful WS handshake already completed. B remains independent. No resume/regrant.
- `shutdown` ⇒ last `event:stopped,reason:SHUTDOWN,listenerClosed:true,runs:[sanitized…]`, emitted only after host disposal + owned port-close check. EOF, control timeout and absolute TTL also revoke/dispose, with reasons `EOF`, `CONTROL_TIMEOUT`, `LEASE_EXPIRED` and `id:null`. No process termination by naked PID. Keep reading stdout to EOF, then await the original child exit.
- Invalid/duplicate/oversized command, repeated start, unknown slot/version ⇒ sanitized `event:error,code:INVALID_INPUT,terminal:true`, then cleanup/stopped; exit 1. No input/exception text is echoed. No init/opt-in/private pipes ⇒ exit 2, no listener. Healthy shutdown/EOF/expiry ⇒ exit 0. Cleanup failure ⇒ exit 1 and `listenerClosed:false`; never treat as GO.

No stdin command injects state/frames or producer heartbeats: those **must** traverse the actual authenticated WS producer. This keeps the runtime → ingress → coordinator → broker → viewer seam real. The only stdin authority operations are initialization and irreversible revocation/shutdown.
