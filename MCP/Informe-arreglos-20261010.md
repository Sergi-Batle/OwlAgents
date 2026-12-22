# MCP host diagnostics

Check the selected transport and host version first. For stdio, keep diagnostics on stderr so that they do not corrupt JSON-RPC. In HTTP mode, validate health separately from authorization and check that the backend key belongs to the configured owner.

When a provider fails to start, check the executable and environment of the account running the API. Run tests against a disposable workspace rather than replaying production session content.
