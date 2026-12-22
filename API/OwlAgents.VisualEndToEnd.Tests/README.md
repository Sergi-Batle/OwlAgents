# Visual functional tests — synthetic loopback only (wave5)

```powershell
# Windows 11, from 
pwsh -NoProfile -File API/OwlAgents.VisualEndToEnd.Tests/Test-VisualEndToEnd.ps1
```

Standalone executable test project (no solution edits, no test discovery dependency). Requires the .NET 10 SDK, an already-populated NuGet cache (`NUGET_PACKAGES` or `%USERPROFILE%\.nuget\packages`) as an additional read-only local feed. No remote restore/audit. Restore/build/logs/results/source snapshots, restored packages and CLI home go exclusively to a unique `%TEMP%\owlagents-visual-e2e-wave5-*` directory. Exit 0 requires **all** scenarios passing, no skips. `execution.json` reports drift of monitored API files; do not accept a drifting run. A direct invocation without `--synthetic-loopback <TEMP-results.json>` exits 2 **before building a host**.

Only a minimal fixture is started: Kestrel bound to **127.0.0.1:0**, with real `ClientWebSocket` and `HttpClient` clients (proxy disabled). No `OwlAgents.Api.Program`, production configuration files, hosted workers, SQL, IIS, service control, browser, user profile, CDP, DEMO URLs, screenshots or desktop input. Listeners and connections belong to the fixture and are disposed; no OS process is killed and no other application/window is touched. JPEGs are generated offscreen in memory by Windows GDI+, stripped of APP/COM segments to preserve the transport gate, and **decoded with every pixel checked** before and after transport. Nothing is captured from the screen and no JPEG is saved to disk.

The API assembly's **real** `MapVisualSocketEndpoints`, `VisualIngestSocket`, `VisualFrameSocket`, `MapVisualSessionEndpoints`, SSE stream, `HttpAgentCallerContext` and CORE manager are exercised. Only the existing internal `AgentApiAuthorization` assertion is source-linked. The fixture auth handler emits synthetic `alice`/`bob` claims and grants project-A/project-B in memory. This does **not** validate the production SQL/API-key handler.

## Two lanes, not fabricated full E2E

1. **Metadata lane**: real CORE `VisualSessionManager` → REST snapshot/health and SSE. Capture stays `P0NoGo` / `DENIED_CAPTURE`, even with `CaptureRequested=true`.
2. **Pixel lane**: separately provisioned **synthetic** `SyntheticVisualSocketBroker` → real ingest/viewer WS and JPEG codec over loopback. Only trusted in-process fixture code can provision a token or grant capture. No provisioning endpoint is mapped.

Both lanes operate simultaneously in one synthetic host for four owner/workspace combinations, but there is **no authority adapter linking CORE metadata to the socket broker**. Tests assert that a CORE tab cannot attach and that socket hello/frames do not create CORE metadata. Matching IDs are not forged to disguise that missing contract. Metadata health correctly continues to advertise `framesEnabled=false`, `ingestEnabled=false`; it does not describe the separate synthetic socket lane.

Coverage includes default/environment/mapping gates, exact five-route surface, policy, owner/workspace isolation, selectors/grants, token identity/one-use/race/TTL, four simultaneous distinct decoded-color streams, credit, real 3-second WS-text STALE/recovery, producer-socket kill and replacement, last-viewer stop/reconnect, capture/grant/feature/2FA revocation, metadata/SSE reconnect, fixture-only host replacement and shutdown. A stop control is used as a producer-credit barrier between transfers; stale speculative wants are not mistaken for a fresh credit.

After revocation, an already-started send cannot be recalled. Tests fully receive the prior frame before revoking, then verify zero later binary frames/counter increments. Depending on receiver/sender scheduling, revocation can produce `DENIED_CAPTURE` text followed by close **or immediate close**; optional text is validated, but safe closure is not mistaken for a new frame. The STALE test strictly requires actual WS text and the exact state/reason.

**Disabled by default. P0/production/DEMO remain NO_GO.** No browser-runtime independence, CDP ACK/stop, WinUI rendering, focus/performance, redaction/privacy or complete CORE-to-runtime E2E acceptance is claimed. Kill means aborting an owned producer connection or stopping the fixture host, not terminating Brave or a production service.
