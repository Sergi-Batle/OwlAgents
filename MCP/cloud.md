# HTTP bridge operations

The bridge has a loopback health endpoint at `/health` and the MCP endpoint at `/mcp`. A healthy bridge can still deny MCP calls: verify unauthenticated requests are rejected and check authorization with a dedicated test identity.

For OAuth, check the HTTPS resource in `/.well-known/oauth-protected-resource/mcp`, validate its issuer, and keep the registered subject and scope specific to the deployment. Compare the bridge version to the published binary after updates. Avoid logging tokens, query strings, or client prompt contents while troubleshooting.

See the [MCP guide](README.md#authenticated-http-bridge) for the available configuration variables.
