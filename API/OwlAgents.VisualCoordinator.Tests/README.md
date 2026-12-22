# Wave6: EXPLICIT FIXTURE-ONLY coordination seam

Run from ``:

```powershell
pwsh -NoProfile -File API/OwlAgents.VisualCoordinator.Tests/Test-VisualCoordinator.ps1
```

New console suite references the real API assembly (not `Program`), CORE manager and WS broker. No existing project/solution edits or test packages. Restore/build/packages/CLI-home/results stay under one unique TEMP root. Only existing local package feeds are read. Build servers/pack/audit disabled. No browser, CDP, OS input/focus, service, SQL or application-session operations. Processes exit normally; no process-name/PID cleanup. Results contain the runner PID and creation time.

`VisualSyntheticSessionCoordinator` is **not installed in DI or endpoints**. Exact environment `VisualSocketSynthetic` **and** `EnableFixtureOnly=true` **and** enabled synthetic manager/broker **and** authenticated identity **and** host workspace grant are required. Defaults are inert. Never expose `ProvisionFixture` as a route.

Trusted host usage:

1. Construct exclusive synthetic manager/broker/coordinator with the same `TimeProvider` and an authoritative host grant callback. Do not share these instances with arbitrary provisioning writers.
2. `ProvisionFixture(caller, CreateVisualRun, ttl, allowSyntheticFrames:false)` creates BOTH lanes with the same GUID/epoch/target/hash; no adoption. Enabling fixture frames must be a separate explicit host decision, never derived from metadata.
3. Deliver the one-use `VisualSyntheticLease.Token` privately. `AcceptFixtureProducer` requires the authenticated owner/workspace plus exact run/lease/generation/token. The returned in-process producer capability is not a DTO/permission for a client.
4. Route fixture observations, heartbeats, disconnects, demand and frame publication through the coordinator. Composition is explicit and defaults false. `CaptureRequested` never grants anything; CORE `VisualCapture` remains false/NONE/P0NoGo.
5. Call `Sweep` on a host-owned schedule; it detects heartbeat timeout (<=5 seconds), grant/lifecycle invalidation and lease expiry. Every coordinator producer operation rechecks liveness too. Revocation flushes broker state before propagating CORE preservation/crash. Dispose revokes all leases. No automatic hosted service is delivered.
6. `Correlate` validates `(owner, workspace, run GUID, browserEpoch, targetId, tabId hash)` and returns **separate** `CoreCaptureAllowed=false` and `SyntheticFixtureFramesAllowed`. This receipt must never be converted to production `VisualCapture` or used as endpoint authorization. Denied/foreign/absent lookups return identical 404/null.

## Transport boundary / blockers

The current broker exposes no public reserve/revoke handle. The seam uses its existing **internal** operations: provision and immediately consume a PRIVATE broker token to reserve a deny-by-default slot; expose a DIFFERENT fixture token controlled by the coordinator. Thus `ProducerAttached` is a reserved in-memory broker slot, **not evidence of a live producer socket**. The fixture token intentionally cannot authenticate against the unmodified old ingest endpoint.

The loopback suite uses real Kestrel on `127.0.0.1:0`, actual REST/SSE and viewer `ClientWebSocket` through the existing endpoint mappers. Producer handshake/observations/heartbeats/crash/publication are in-process synthetic seam calls; demand uses a recording WebSocket double. JPEGs are **structural envelope vectors**, not decoded pixels or captures. No claim of a real producer WS, browser crash, autoprovisioning runtime, WinUI rendering, FPS, P0, DEMO privacy acceptance or complete E2E.

Future wiring requires an agreed producer identity/lease/heartbeat wire schema and owned lifecycle callbacks, public broker reservation/revocation API, a trusted runtime GUID/provisioning contract, unified host scheduling and authorization checks, and original P0 acceptance. The existing ingest cannot be wired by merely mapping equal IDs or accepting the fixture token. Production and `NO_GO_FOR_MUTATIONS` remain **NO_GO**.

An already-started WS send cannot be recalled. Revocation tests drain the preceding frame, reserve fresh credit, revoke, then require no later binary/send increment. Existing viewer termination can be text+close or a terminal `ConnectionClosedPrematurely` (logged explicitly); this is safe-denial acceptance, not graceful-close acceptance.
