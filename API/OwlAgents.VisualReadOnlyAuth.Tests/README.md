# Read-only auth wave13 — original API-key handler without metadata DML

```powershell
# . Default invocation is inert (exit 2).
pwsh -NoProfile -File API/OwlAgents.VisualReadOnlyAuth.Tests/Test-AuthReadOnlyWave13.ps1 -BuildOnly
pwsh -NoProfile -File API/OwlAgents.VisualReadOnlyAuth.Tests/Test-AuthReadOnlyWave13.ps1 -Offline -Regression
pwsh -NoProfile -File API/OwlAgents.VisualReadOnlyAuth.Tests/Verify-AuthReadOnlyWave13.ps1 -Root <own TEMP evidence root>
```

Closes the two auth blockers Wave12 left open in `API/docs/test-visual-evidence/metadata-wave12.md`: the valid-key `TouchAsync`/`LastSeenAt` **DML** performed before the metadata handler, and the lack of active-key revocation on an already open SSE.

These tests exercise the **actual** `AgentApiKeyHandler` registered under the **actual** `AgentApiKeyHandler.SchemeName`, asserted at startup (`scheme.HandlerType == typeof(AgentApiKeyHandler)`); there is no alternate, synthetic or relaxed authentication handler. Only its data access is replaced, through the `IAgentApiKeyStore` seam, by a fake store that **poisons `TouchAsync`** (any attempt throws and is counted) and verifies every lookup is the original 64-char lowercase SHA-256 hash, never a raw token. A `PoisonSqlFactory` registered as `ISqlConnectionFactory` throws on any real connection attempt, and the fixture asserts the expected number of attempts on dispose: **no real SQL is ever opened, read or written**, and nothing touches PRE or production.

Everything runs on an in-memory ASP.NET **TestServer** with no listener, no socket, no productive `Program`, no installed API, no browser, no Node and no WinUI app. Restore/packages/bin/obj/logs live under a unique TEMP root using local feeds only.

## What the suite proves

- **Zero DML for visual reads.** The three opted-in read-only GETs (`/health`, `/sessions`, `/events`) authenticate with the original Bearer/`X-Owl-Api-Key` credential, perform their own original hash SELECT, and never call `TouchAsync`. `LastSeenAt` stays null.
- **Normal routes keep their semantics.** `/api/v1/agents/*` and the legacy `/api/agents/*`, GET and POST, still perform exactly one lookup **and** one best-effort `Touch` per request, with the original claims, the original scope split order, and no added role. A failing `Touch` still does not break authentication.
- **The opt-in is a server endpoint permission, not input.** It requires the trusted `VisualReadOnlyAuthentication.Instance` metadata on a single-method GET route whose raw pattern is one of the three visual paths. A client cannot opt out of `Touch` via query, header or path, and reusing the marker on another endpoint does not exempt that endpoint. A protected visual path reached without the marker, or with `UseAuthentication` before `UseRouting`, **denies** instead of authenticating early and writing DML.
- **No bypass.** Missing, unknown, disabled and disabled-row-from-a-bad-store credentials are all 401; Bearer precedence never falls back to a valid API-key header; default DI still uses the original SQL adapter; read-only auth never grants capture and never mints a read-only role.
- **Revocation reaches an open SSE.** Disable, owner change, client change, scope shrink/expand and lookup failure all end the stream with no further entity events, as does losing the Wave12 feature flag or workspace grant. A display-name change does not: only authority fields are fingerprinted.
- **Failure is denial, never stale-allow.** A failing or timed-out revalidation SELECT terminates the stream and 401s new requests, with no credential, hash or store diagnostic in the body or the logs (asserted against captured logs on dispose).
- **Concurrency.** Simultaneous requests never share an authentication result: each performs its own lookup. Distinct keys never bleed owner identity or grants. Many live streams coalesce into **one** shared revalidation SELECT rather than one poll per stream, and a single observed rejection revokes all of them before the next entity is emitted. A revoked hash neither grants nor poisons a valid neighbour in the same partition, and every fake store session is disposed.

## The validation pool

`VisualApiKeyValidationPool` is an ephemeral, bounded, host/DB-partition/key scoped coalescer for the **subsequent liveness checks of an already authenticated live request**. It is not an authentication cache: every HTTP request still runs its own original lookup. It holds no plaintext credential, no negative-auth cache, no background poller, no claims mutation and no `Touch`. Entries are keyed by token hash inside a partition keyed by the store's `ValidationPartition` (the connection factory for the SQL adapter), inside a `ConditionalWeakTable` keyed by `IHostApplicationLifetime`, so hosts and databases never share state. Liveness is bounded by `RefreshAfter` (1 s) and `MaximumAge` (2 s); a partition holds at most 128 keys and fails closed when full.

Scope, wire behaviour, limits and results: `API/docs/test-visual-evidence/auth-readonly-wave13.md`. **P0/OS/DEMO NO_GO and NO_GO_FOR_MUTATIONS remain unchanged.**
