# OwlAgents

OwlAgents is a self-hosted orchestrator for Claude Code, Codex, Pi, and Grok Build sessions. It gives operators and MCP clients a common way to start sessions in approved workspaces, follow incremental output, resume work, and coordinate groups of agents. The provider CLIs run on the host; OwlAgents does not bundle them or their credentials.

| Directory | Role |
| --- | --- |
| [`API/`](API/README.md) | ASP.NET Core API, provider adapters, sessions, workspaces, and persistence for PostgreSQL or SQL Server. |
| [`CLI/`](CLI/) | `owlagents` command-line client for the API, local audit, and MCP profiles. |
| [`MCP/`](MCP/README.md) | Model Context Protocol server: local stdio or an authenticated Streamable HTTP bridge. The CLI and MCP share a client library. |

## Prerequisites

- .NET 10 SDK and access to NuGet.org for the initial restore.
- PostgreSQL or SQL Server. Offline tests do not need a database or provider credentials. The MCP test suite uses PowerShell (`powershell.exe` on Windows or `pwsh` elsewhere).
- Install and authenticate only the provider CLIs you use, under the account running the API. Review workspace access and provider permissions before starting sessions.

## Run locally

For the PostgreSQL profile, create an empty `owlagents` database and configure the connection in your environment or user-secrets store. The following example assumes local PostgreSQL authentication is already configured:

```sh
export ConnectionStrings__OwlAgents='Host=127.0.0.1;Database=owlagents'
dotnet run --project API/OwlAgents.Api --no-launch-profile -- --postgres
```

This profile applies migrations, binds to `127.0.0.1:5181`, and bootstraps a local API key in the application data directory. On Windows, use `$env:NAME = 'value'` to set the environment variables in PowerShell. See the [API guide](API/README.md) for the key file, SQL Server setup, and workspace configuration. `appsettings.json` contains credential-free local defaults; [`appsettings.Example.json`](API/OwlAgents.Api/appsettings.Example.json) lists settings you can override. Keep secrets out of the checkout.

Set `OWLAGENTS_API_URL` to the running API (for example, `http://127.0.0.1:5181`) and populate `OWLAGENTS_API_KEY` from your local key file or secret store. Then run:

```sh
dotnet run --project CLI/OwlAgents.Cli -- agent workspaces --json
dotnet run --project MCP/OwlAgents.Mcp
```

Launch the second command from an MCP client for stdio; stdout is reserved for the protocol. For remote clients, see the [HTTP bridge setup](MCP/README.md#authenticated-http-bridge). Keep the bridge on loopback behind a trusted TLS proxy, authenticate clients, and limit which agents and workspaces the bridge can access.

## Build and test

```sh
dotnet build API/OwlAgents.slnx
dotnet build CLI/OwlAgents.Cli/OwlAgents.Cli.csproj
dotnet build MCP/OwlAgentsMcp.slnx
dotnet test API/OwlAgents.slnx --filter 'Category!=Integration&Category!=Postgres'
dotnet test MCP/OwlAgentsMcp.slnx
```

The MCP solution includes the CLI and its tests. See [API testing](API/README.md#testing) for database integration and offline visual fixtures.

## License

[MIT](LICENSE)
