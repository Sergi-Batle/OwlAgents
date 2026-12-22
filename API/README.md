# OwlAgents API

The API owns provider execution, workspace and agent configuration, persisted session state, and authorization. The projects are layered: `BaseTypes` and `Contracts` define the data and wire types, `Database` owns persistence, `Core` implements orchestration, and `Api` exposes HTTP endpoints.

## Configuration

Settings are read from `OwlAgents.Api/appsettings.json`. See [`appsettings.Example.json`](OwlAgents.Api/appsettings.Example.json) for the configuration shape; the example is not loaded by the application. Override settings with ASP.NET Core environment variables (nested keys use `__`) or a local secret store. Keep API keys, database passwords, and provider credentials out of configuration committed to Git.

| Variable | Purpose |
| --- | --- |
| `ConnectionStrings__OwlAgents` | Connection string for the selected database provider. |
| `Agents__DataDirectory` | Optional absolute path for runtime files, generated key material and Pi session data. Use a user-owned directory outside the checkout. |
| `Agents__AdminToken` | Enables provisioning clients and machines. Set a strong value in a secret store only when needed. |
| `Agents__SessionTokenSecret` | Optional signing secret for session credentials. If unset, the API attempts to generate and store one in its data directory. |
| `Agents__RequireApiKey` | Keep `true` in normal operation. |
| `Agents__AllowAnonymousLoopback` | Defaults to `false`. Do not enable on an API reachable through a reverse proxy. |

### PostgreSQL local profile

1. Create a dedicated PostgreSQL database and set `ConnectionStrings__OwlAgents` in your environment. The database role must be able to apply migrations in that database.
2. Start the API with `dotnet run --project API/OwlAgents.Api --no-launch-profile -- --postgres`. `--postgres --migrate` exits after applying the schema. See [`appsettings.PostgreSql.json`](OwlAgents.Api/appsettings.PostgreSql.json) for this profile's loopback and provider defaults.
3. Set `OWLAGENTS_API_URL` to `http://127.0.0.1:5181`. Give the CLI or MCP the generated `api-key.txt` value via `OWLAGENTS_API_KEY`, without echoing it to a terminal or saving it in source control. The default data directory is `%LOCALAPPDATA%/OwlAgents` on Windows, `~/Library/Application Support/OwlAgents` on macOS, and `$XDG_DATA_HOME/OwlAgents` (or `~/.local/share/OwlAgents`) on Linux.

The profile bootstraps a workspace named `macos-local` for compatibility. Inspect its configured root and register a different workspace if needed. This profile does not use the remote machine bridge.

### SQL Server

Create a dedicated `OwlAgents` database and initialize it using [`Schema.sql`](OwlAgents.Database/Schema.sql), for example with `sqlcmd` and Windows integrated authentication on a local SQL Express instance:

```powershell
sqlcmd -S '(local)\SQLEXPRESS' -E -b -d OwlAgents -i API/OwlAgents.Database/Schema.sql
dotnet run --project API/OwlAgents.Api --no-launch-profile
```

The default address is `http://127.0.0.1:5081`. For first-time provisioning on an isolated loopback instance with no proxy, set `Agents__AdminToken` and temporarily enable `Agents__AllowAnonymousLoopback`. Call `POST /api/v1/agents/clients` with `adminToken`, `clientId`, and optionally `ownerUserId`. Store the returned API key securely: the server persists only its hash. Disable anonymous access and remove the provisioning token when finished. Do not send credentials to a remote HTTP endpoint without TLS.

### API usage and workspaces

- `GET /health` checks the database connection. `GET /api/v1/agents/identity` identifies the running profile.
- Authenticate agent requests with the `X-Owl-Api-Key` header. Use `GET /api/v1/agents/workspaces` to discover registered workspaces. An administrator can register a workspace with `POST /api/v1/agents/workspaces`.
- Start a session with a workspace ID and an optional relative path. The server confines the relative path to the configured workspace root. Keep raw paths disabled unless explicitly needed.
- Session output and changes support cursors for incremental reads. Webhook integrations should verify the signature against the exact HTTP body.

## Testing

```sh
dotnet build API/OwlAgents.slnx
dotnet test API/OwlAgents.slnx --filter 'Category!=Integration&Category!=Postgres'
```

SQL Server integration tests require local SQL Express with integrated authentication and permission to create a disposable database. Set `OWLAGENTS_TEST_DATABASE` to a unique name beginning with `OwlAgentsTests` and use `--filter 'Category=Integration'`. The fixture may drop and recreate that database. PostgreSQL integration tests (`--filter 'Category=Postgres'`) use `OWLAGENTS_POSTGRES_TEST_CONNECTION` and require a separate database whose name ends in `_tests`.

The `OwlAgents.Visual*.Tests` projects are standalone offline executables, not xUnit test adapters. Their local READMEs describe the test modes. They use in-memory fixtures or synthetic loopback peers; no live provider is needed.
