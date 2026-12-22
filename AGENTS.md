# Working on OwlAgents

- Keep `API/` independent of the CLI and MCP hosts. `CLI/` and `MCP/` should use the shared HTTP client rather than reading or writing API state directly.
- Treat API keys, provider credentials, local session recordings, and workspace paths as private. Use synthetic fixtures and reserved example domains in tests and documentation.
- Run the offline build and test commands in [README.md](README.md) before proposing a change. Database integration must use disposable databases; never run it against an application database.
- The API and MCP guides describe each component's configuration and security boundaries.
