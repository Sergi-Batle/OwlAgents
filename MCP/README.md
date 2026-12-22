# OwlAgents MCP and CLI

The MCP server exposes OwlAgents sessions, workspaces, providers, prompts, and related workflows to MCP clients. `CLI/OwlAgents.Cli` uses the same client library. Both normally communicate with the API at `http://localhost:5081`; set `OWLAGENTS_API_URL` to select another API and set `OWLAGENTS_API_KEY` through the process environment or your secret store.

## Local stdio

```sh
dotnet publish MCP/OwlAgents.Mcp/OwlAgents.Mcp.csproj -c Release -o artifacts/mcp
dotnet publish CLI/OwlAgents.Cli/OwlAgents.Cli.csproj -c Release -o artifacts/cli
```

Configure the MCP client's launch command as `dotnet` with the full path to `OwlAgents.Mcp.dll` as its sole argument. Use [`clients/mcp.json.example`](clients/mcp.json.example) or [`clients/pi.mcp.json.example`](clients/pi.mcp.json.example) as a template. Do not put actual API keys in the template. The host defaults to stdio; the MCP client sends protocol messages to stdin and reads replies from stdout.

Run `dotnet artifacts/cli/OwlAgents.Cli.dll help` for CLI syntax. Start by listing providers, workspaces, and agent configurations. Choose a registered workspace and use the returned session ID for output, follow-up turns, waits, or stop operations. Use a stable idempotency key when retrying session creation.

## Authenticated HTTP bridge

Set `OWLAGENTS_MCP_TRANSPORT=http` to use Streamable HTTP. The bridge listens on loopback (default port `5082`, overridden by `OWLAGENTS_MCP_HTTP_PORT`) and serves MCP at `/mcp`. Terminate TLS at a trusted proxy. Do not expose the backend API or raw loopback listener. Configure a dedicated backend API key and owner, and restrict the bridge to the workspaces and agent configurations it needs.

| Variable | Purpose |
| --- | --- |
| `OWLAGENTS_API_URL`, `OWLAGENTS_API_KEY` | Backend endpoint and dedicated authenticated client key. |
| `OWLAGENTS_MCP_BACKEND_OWNER` | Owner associated with that backend key. |
| `OWLAGENTS_MCP_ALLOWED_WORKSPACE_IDS` | Comma-separated workspace IDs, no wildcards. |
| `OWLAGENTS_MCP_ALLOWED_AGENT_IDS` | Comma-separated numeric agent configuration IDs. |
| `OWLAGENTS_MCP_ALLOWED_HOSTS`, `OWLAGENTS_MCP_ALLOWED_ORIGINS` | Add only exact host names or exact origins for your deployment. |
| `OWLAGENTS_MCP_AUTH_MODE` | `bearer` or `oauth`. |
| `OWLAGENTS_MCP_BEARER_TOKEN` | For `bearer` mode, set a randomly generated secret with at least 32 characters. |
| `OWLAGENTS_MCP_OAUTH_AUTHORITY`, `OWLAGENTS_MCP_OAUTH_RESOURCE`, `OWLAGENTS_MCP_OAUTH_SUBJECT` | For `oauth` mode, use your HTTPS authority, the HTTPS `/mcp` resource, and the authorized subject. |
| `OWLAGENTS_MCP_OAUTH_SCOPE` | Required OAuth scope, default `owlagents`. |

Verify `/health`, then ensure `/mcp` rejects unauthenticated requests. For OAuth, also verify the advertised protected-resource metadata. Do not enable full access unless the OAuth deployment and its loopback backend are both trusted. See [HTTP operations](cloud.md) for verification details.

## Build and test

```sh
dotnet build MCP/OwlAgentsMcp.slnx
dotnet test MCP/OwlAgentsMcp.slnx
```

The solution covers the MCP server, shared client library, CLI, and test project. The offline suites use synthetic credentials, sessions and transports; they do not call live providers.
