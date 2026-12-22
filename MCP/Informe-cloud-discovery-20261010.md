# OAuth discovery checklist

For an OAuth deployment, send an unauthenticated MCP request and verify that it returns `401` with a protected-resource challenge. The protected-resource response must name the exact public HTTPS endpoint and the authorization server. The token must use the configured issuer, audience, subject, and scope. Check this with disposable clients and never record credentials or raw authorization headers in diagnostics.
