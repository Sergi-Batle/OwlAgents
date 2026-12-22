namespace OwlAgents.Api.Endpoints;

/// <summary>Read-only subscription quota, separate from per-session usage.</summary>
internal static class ProviderQuotaEndpoints
{
    public static void MapProviderQuotaEndpoints(this WebApplication app)
    {
        foreach (var prefix in new[] { "/api/agents", "/api/v1/agents" })
        {
            app.MapGet(prefix + "/providers/quota",
                async (string? provider, bool? refresh, GrokQuotaService service, CancellationToken ct) =>
                    provider is not null && !provider.Equals("grok", StringComparison.OrdinalIgnoreCase) &&
                    !provider.Equals("grokpi", StringComparison.OrdinalIgnoreCase) &&
                    !provider.Equals("xai", StringComparison.OrdinalIgnoreCase)
                    ? Results.BadRequest(new { code = "unsupported_provider", provider })
                    : Results.Ok(await service.GetAsync(refresh ?? false, ct)))
                .RequireAuthorization(AgentSessionEndpoints.PolicyName)
                .WithTags("agents");
        }
    }
}
