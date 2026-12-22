# Wave9 fixture interop — local private host v1

**Ready for an external adapter; not browser/WinUI/product acceptance.** Host uses the real wave8 `VisualSyntheticCoordinatorIngress`, CORE, broker and WS endpoints. No production API/service or new HTTP issuance endpoint. No Brave/Node/WinUI launched by this code. **P0/OS/DEMO NO_GO · NO_GO_FOR_MUTATIONS unchanged.**

- **Exact stdin/stdout + WS protocol:** [FixtureInteropWave9.CONTRACT.md](FixtureInteropWave9.CONTRACT.md).
- **Machine-readable JSON Schema:** [FixtureInteropWave9.protocol.schema.json](FixtureInteropWave9.protocol.schema.json), `urn:owl:visual:fixture-interop:v1`.
- **Execution evidence/blockers:** `API/docs/test-visual-evidence/interop-wave9.md`.

```powershell
# Build only, all artifacts in a new TEMP root; emits sanitized build.json descriptor:
pwsh -NoProfile -File API/OwlAgents.VisualCoordinatorIngress.Tests/FixtureInteropWave9.Build.ps1 -Build
# External parent spawns descriptor.executable + descriptor.arguments directly with PRIVATE pipes:
dotnet <descriptor.hostDll> --host --fixture-only --private-stdio
# Tests create their own child hosts, no browser:
pwsh -NoProfile -File API/OwlAgents.VisualCoordinatorIngress.Tests/FixtureInteropWave9.Build.ps1 -Test
# Read-only process/manifest postflight over that test evidence (no browser/listener):
pwsh -NoProfile -File API/OwlAgents.VisualCoordinatorIngress.Tests/FixtureInteropWave9.Verify.ps1 -Root <evidence-root>
```

**Never tee/log/persist the host's raw stdout.** Only its authorized parent consumes the redirected stdin/stdout/stderr pipes. `ready` has no credentials; `start` supplies the runtime's canonical GUID, epoch, target/context, owner/workspace and explicit synthetic opt-in. A single private `provisioned` response supplies per-role HTTP credentials, coordinator token, exact hello/state templates, lease/generation/tab/coreServerGeneration and loopback WS URLs. No secret files, argv, environment or HTTP issuance.

Wire envelope: `schema="owl.visual.fixture-interop/v1"`; stdin JSONL uses `op,id`; stdout JSONL uses `event,sequence,id,sessionId`. Operations: **start, ping, inspect, revoke, shutdown**. EOF, 5-second control silence or absolute TTL revoke and dispose autonomously. `start` timeout 15 s. Keepalive never renews TTL.

External producer MUST understand actual WS **`accepted` and `observed(sequence)`**, send strict increasing **heartbeat** through WS, report measured readiness/visibility/focus/composition (template defaults false), and publish only on broker **want(1)**. Parent pipe cannot inject states/frames/HB. Valid unsolicited frames are dropped, not delivered. Metadata capture remains denied even during explicit synthetic transport.

A real-token **process host → authenticated WS → viewer** smoke already passed before broadening tests; full local coverage includes two producers/two viewers, credit/drop, pending-frame revocation, independent B, scoped role auth, TTL, EOF and control timeout. Consult the evidence for the final counts and any preparation failures. The next McpWeb round must still bind its approved new-profile HANDLE+FILETIME+JobObject runtime and repeat LIVE with the new protocol; do not reuse its legacy client unchanged.
