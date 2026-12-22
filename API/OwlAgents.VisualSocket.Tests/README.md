# Visual sockets — synthetic-only isolated host

Run from PowerShell 7:

```powershell
pwsh -NoProfile -File API/OwlAgents.VisualSocket.Tests/Test-VisualSocketsSynthetic.ps1
```

The independent executable uses TestServer and in-memory WebSockets, not VSTest sockets or product Program. The API project is referenced for compilation only. All transitive build/restore outputs, source snapshots, manifests and reports are placed in a unique TEMP directory. Restore uses only the local package feed; no product bin/obj are reused. No service, listener, browser, CDP, SQL, real API key or DEMO endpoint is used.

The fixture authentication handler emits the actual API claim names for synthetic principals. The unchanged `HttpAgentCallerContext`, workspace scope/grants, and `AgentApiAuthorization` assertion are exercised. This is **not** a test of the database-backed API-key handler.

Exit 0 means all transport cases passed and input source hashes remained stable. A changed source invalidates the run. `results.json` includes individual results and foreground/cursor observations sampled approximately every 20 ms, without activating anything. Foreground activity is reported as inconclusive for focus, not attributed to tests. These observations are not P0 runtime isolation evidence.

The JPEG fixture is a deliberately structural synthetic envelope (1×1), not a screenshot or codec/render/performance test. No frames are saved. The transport accepts only a pre-provisioned run; it cannot discover workers, adopt epochs, issue tokens over HTTP or authorize itself from worker claims. A future CORE/runtime adapter remains pending.

Full protocol, gates and evidence: `API/docs/test-visual-evidence/ws-wave4.md`. P0 and production remain **NO_GO**.
