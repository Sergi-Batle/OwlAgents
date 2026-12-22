# Grok subscription quota in OwlAgents

## Contract

- HTTP: GET /api/v1/agents/providers/quota?provider=grok&refresh=false
- Legacy alias: GET /api/agents/providers/quota
- MCP: owl_provider_quota(provider="grok", refresh=false)
- This endpoint is covered by the existing AgentApi authorization policy.
- Quota belongs to a Grok subscription account. It is not session token usage from owl_agent_usage.
- Data source: undocumented cli-chat-proxy.grok.com/v1/billing?format=credits, with non-credits monthly fallback.
- This is not a stable public xAI API. A schema/auth change must return unavailable, not invented data.

## Response

status: ok | partial | unavailable | auth_required
window: weekly | monthly | unknown
usedPercent, remainingPercent: nullable decimal (never inferred from local tokens)
periodStart, resetsAt: nullable UTC timestamps
productUsage: array of {product, usagePercent}
observedAt, freshness: fresh | cached
onDemandCap, onDemandUsed: optional credits

Weekly data is accepted only for an explicit WEEK period. Unified-billing
accounts may expose only a monthly included allowance; label this **monthly**
and do not present it as a weekly quota. No actual account percentage was
verified during implementation.

## Credentials and safety

Only user-local OAuth files are read, without logging values:
- %USERPROFILE%\.grok\auth.json (OIDC entry; expires_at, key)
- %USERPROFILE%\.pi\agent\auth.json (OAuth xai / xai-oauth; expires, access)

No API keys, refresh tokens or cookies are sent or exposed. This service does
not refresh credentials: use grok login or Pi /login xai if authorization has
expired. Cache TTL 5 min; forced refresh is throttled to >=30 sec. All outbound
HTTP targets are fixed in code. API deployment must not interrupt running or
queued agent sessions.

## Verification

API: dotnet test API/OwlAgents.Tests/OwlAgents.Tests.csproj --filter FullyQualifiedName~GrokQuotaTests
MCP: dotnet test MCP/OwlAgents.Tests/OwlAgents.Tests.csproj --filter FullyQualifiedName~ToolMetadataTests

For live quota: after safe deployment, query owl_provider_quota. If status is
unavailable or auth_required, do not display 0%; inspect the error category,
account OAuth age, and current upstream billing contract.
