# MCP and CLI regression checklist

- Resolve workspace IDs against the configured backend. Do not assume a workstation path or agent configuration is present.
- Reuse the session handle and output cursor when resuming a wait. Use a stable idempotency key for retried starts.
- Check cancellation, terminal state, and structured JSON responses with the offline MCP and CLI tests before publishing a binary.
