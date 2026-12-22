using Microsoft.AspNetCore.Routing;

namespace OwlAgents.Api.Agents;

// Immutable SERVER endpoint permission. Not a claim/role, header, query, environment flag or
// prefix-based exemption. Only the three read-only visual mappings opt in; auth is still original.
internal sealed class VisualReadOnlyAuthentication
{
    internal static readonly VisualReadOnlyAuthentication Instance = new();
    private VisualReadOnlyAuthentication() { }

    internal static bool IsOptedIn(HttpContext http)
    {
        var endpoint = http.GetEndpoint();
        return HttpMethods.IsGet(http.Request.Method) && endpoint is RouteEndpoint route &&
            ReferenceEquals(endpoint.Metadata.GetMetadata<VisualReadOnlyAuthentication>(), Instance) &&
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: 1 } methods &&
            HttpMethods.IsGet(methods[0]) && IsPath(route.RoutePattern.RawText);
    }
    internal static bool IsProtectedReadPath(HttpContext http)
        => HttpMethods.IsGet(http.Request.Method) && IsPath(http.Request.Path.Value?.TrimEnd('/'));

    private static bool IsPath(string? path) => path is not null &&
        (path.Equals("/api/v1/agents/visual/health", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("/api/v1/agents/visual/sessions", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("/api/v1/agents/visual/events", StringComparison.OrdinalIgnoreCase));
}

internal interface IVisualApiKeyLease : IDisposable
{
    bool IsCurrent { get; }
    Task<bool> RefreshAsync(CancellationToken ct);
}
