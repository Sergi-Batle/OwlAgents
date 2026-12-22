# Wave8 — runtime fixture → coordinator → WS broker → viewer

Standalone executable tests. **SYNTHETIC ONLY; P0/OS DEMO NO_GO and NO_GO_FOR_MUTATIONS remain unchanged.**

```powershell
# 
pwsh -NoProfile -File API/OwlAgents.VisualCoordinatorIngress.Tests/Test-VisualCoordinatorIngress.ps1 -IncludeRegressions
```

No productive `Program`, services, SQL, browser/CDP, foreground/input, real credentials or capture. New Kestrel hosts bind only `IPAddress.Loopback:0`; the actual address is checked via `IServerAddressesFeature`. Disposal verifies every owned listener rejects new TCP connections. Process cleanup uses natural exit, never PID termination.

The script restores/builds to a unique TEMP root with isolated packages/CLI home, only existing local feeds, no audit/build servers. Exact source snapshots, SHA-256 manifests, logs and JSON results stay in TEMP. Direct execution needs `--fixture-only <existing-TEMP-directory>/results.json`; otherwise exit 2 before host startup. Windows is required solely for the existing offscreen JPEG encoder/decoder. No silent skips.

## Opt-in and ownership

All are required: environment **exactly** `VisualSocketSynthetic`, existing synthetic socket flags, host-registered `VisualSyntheticCoordinatorIngress`, `VisualSyntheticCoordinatorOptions.EnableFixtureOnly=true`, exact authenticated owner/workspace grant and host-only `ProvisionFixture`. `allowSyntheticFrames` defaults false. Endpoint selection additionally requires **`Visual:SyntheticCoordinatorIngressEnabled=true`**; absent/false preserves the legacy ingest contract, not the new lease contract. Explicit true + missing/disabled adapter denies without fallback. Nothing is registered in productive `Program.cs`.

The adapter privately owns the unchanged wave6 coordinator. It does not create an independent run or metadata lane: one host-issued `CreateVisualRun` supplies all CORE and broker identifiers. The old private broker reservation token is consumed internally, never exported; only the coordinator lease token can accept a fixture producer on the new branch. Legacy ingest cannot authenticate that token. The synthetic host must own its manager/broker exclusively and route fixture operations through the adapter. The fixture grant predicate shares exact configuration grants and feature gates with the endpoint.

## Fixture wire contract

- URI only contains `workspaceId`; never tokens. `Origin`, extra/duplicate queries, missing grants are denied as before.
- First bounded text message (3-second timeout): `op=hello`, `token`, `ownerUserId`, `workspaceId`, canonical GUID `runId`, `leaseId`, numeric `generation`, `browserEpoch`, `targetId`, derived `tabId`, `browserContextId`, `coreServerGeneration`. Owner/workspace in JSON are assertions, **not authority**; they must match the authenticated caller and selected grant. Exact shape rejects duplicate/extra fields. One winner, one use.
- Server replies `op=accepted`. This means fixture producer accepted, **not capture authorized**.
- State text: `op=state`, `runId`, `leaseId`, `generation`, `browserEpoch`, `targetId`, `tabId`, `browserContextId`, `status`, booleans `ready`, `visible`, `focused`, `composited`, `captureRequested`. Identity cannot be replaced. Successful state receives `op=observed, sequence=<monotonic count>` on the single control sender after CORE commit. This ACK is not a pixel permission.
- Heartbeat: `op=heartbeat, sequence=<strictly increasing positive Int64>`, bound to the accepted lease/socket. It never extends the absolute TTL. Replay/malformed messages close/retire the producer; timeout ≤5 s. A connection-local 20 ms control loop checks liveness even when receive is idle; no production worker is installed. Unaccepted reservations still require explicit host `Sweep` (or another coordinator operation) for proactive CORE retirement.
- Existing broker `want/stop`, viewer credit controls, v1 binary header/JPEG and `VisualFrameSocket` are unchanged. Borrowed wave5 codec checks every decoded pixel of synthetic 32×24 color markers.

`CaptureRequested` does not grant anything. CORE, REST health and snapshots stay `capture.allowed=false`, `mode=NONE`, `DENIED_CAPTURE`, `framesEnabled=false`, `ingestEnabled=false`, even while explicit host authority allows the separate synthetic-only transport.

## Send cut and regressions

Only coordinator-reserved broker runs acquire the explicit fixture send guard; legacy runs take their original code path. Lock order is **ingress → coordinator → broker**. The guard runs outside the broker lock, rechecks lease/heartbeat/CORE identity/lifecycle and host grant, then initiates `SendAsync` under the same ingress lock as host revocation. Broker retirement flushes pending buffers/credits before CORE propagation. An already initiated network send cannot be recalled.

LIVE tests first deliver/drain frame 1, enqueue frame 2 behind 1 FPS pacing, prove `Accepted=2/Sent=1`, revoke and require termination with no further binary. A separate deterministic test uses a recorder for only the final send (actual WS producer upstream) to prove external CORE loss is rechecked with no `Sweep`; this recorder test is **not** called LIVE viewer evidence. A small reflection barrier observes both real viewers' credits without sleeps or authority injection.

`-IncludeRegressions` also rebuilds and executes unchanged wave6 coordinator (42), wave5 end-to-end (28) and wave4 socket (86) suites against the changed API assembly. No filters/skips. Existing JPEG, legacy token, framing, scope and environment contracts must still pass. See `API/docs/test-visual-evidence/ingest-wave8.md` for execution roots, hashes, initial failures and blocker matrix.
