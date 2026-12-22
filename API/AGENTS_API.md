# API maintenance

The API is the authority for workspace validation, session ownership, and provider execution. Keep v1 and legacy route adapters on the same handlers. Bind the caller to authenticated credentials; never use caller-supplied owner or proxy headers as proof of identity. Keep the remote machine bridge disabled in the local-only profile.

## Sessions and state

- Resolve workspace IDs against the catalog and constrain relative paths to the registered workspace root. Raw paths are opt-in.
- Keep idempotency, session reuse, output cursors, and owner scoping intact when changing session or wait behavior. A stopped provider session may be resumed without creating a new OwlAgents session when that adapter supports it.
- Model and prompt selection belong to the catalog. Keep provider-specific behavior inside its adapter and maintain the public DTOs and capability discovery.
- Group membership and inter-agent messages must be checked against the session owner and a valid session credential. Do not write session credentials to output or logs.

## Visual metadata

Visual read-only endpoints require authenticated owner and client claims even if the generic agent policy allows anonymous loopback. Keep visual reads free of state updates, including credential usage bookkeeping on marked read-only routes. Scope snapshots to the current workspace and owner, recheck access on event streams, and do not surface sensitive browser or target fields. Metadata must never grant capture or mutation access. The visual metadata and read-only authorization suites cover these boundaries without external services.

## Validation

Follow the [API guide](README.md#testing). Keep test databases disposable and use synthetic credentials, URLs, and documents. When changing persistence, update the SQL Server schema, any upgrade migration, and the PostgreSQL implementation as appropriate.
