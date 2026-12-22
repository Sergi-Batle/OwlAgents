using System.Net;
using OwlAgents.Api.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Endpoints;

/// <summary>
/// Explicit test-host-only mapping. Does not install middleware/DI or modify Program.cs.
/// CORE has no frame/producer authority contract: connecting it is deliberately pending.
/// </summary>
public static class VisualSocketEndpoints
{
    public const string SyntheticEnvironment = "VisualSocketSynthetic";

    public static void MapVisualSocketEndpoints(this WebApplication app)
    {
        // A flag alone can never open these routes in Development/Production.
        if (!app.Environment.IsEnvironment(SyntheticEnvironment) ||
            !bool.TryParse(app.Configuration["Visual:SyntheticSocketsEnabled"], out var enabled) || !enabled)
            return;

        var group = app.MapGroup("/api/v1/agents/visual")
            .RequireAuthorization(AgentSessionEndpoints.PolicyName).WithTags("agents-visual-synthetic-only");
        group.MapGet("/ingest", async (HttpContext http, IAgentCallerContext caller, IHostApplicationLifetime lifetime) =>
        {
            VisualSessionEndpoints.NoStore(http);
            var broker = http.RequestServices.GetService<SyntheticVisualSocketBroker>();
            var scope = VisualSessionEndpoints.ResolveScope(http, caller);
            bool Authorized() => Available(http, broker, scope);
            if (!Authorized()) { http.Response.StatusCode = 404; return; }
            // Secrets belong only in the bounded first WS message, never URI/headers/loggable query strings.
            if (http.Request.Query.Keys.Any(k => k != "workspaceId")) { http.Response.StatusCode = 404; return; }
            // Explicit fixture-only opt-in; a missing/disabled coordinator MUST NOT fall back
            // to the legacy token contract. No registration or production authority is installed.
            if (bool.TryParse(app.Configuration["Visual:SyntheticCoordinatorIngressEnabled"], out var coordinatorIngress) && coordinatorIngress)
            {
                var ingress = http.RequestServices.GetService<VisualSyntheticCoordinatorIngress>();
                if (ingress?.Enabled != true) { http.Response.StatusCode = 404; return; }
                if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = 400; return; }
                await ingress.RunAsync(http, caller, scope.WorkspaceId, Authorized, lifetime.ApplicationStopping);
            }
            else
            {
                if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = 400; return; }
                await VisualIngestSocket.RunAsync(http, broker!, scope.OwnerUserId, scope.WorkspaceId,
                    Authorized, lifetime.ApplicationStopping);
            }
        });
        group.MapGet("/tabs/{tabId}/frames", async (HttpContext http, string tabId, IAgentCallerContext caller,
            IHostApplicationLifetime lifetime) =>
        {
            VisualSessionEndpoints.NoStore(http);
            var broker = http.RequestServices.GetService<SyntheticVisualSocketBroker>();
            var scope = VisualSessionEndpoints.ResolveScope(http, caller);
            bool Authorized() => Available(http, broker, scope);
            if (!Authorized() || tabId.Length != 24 || !tabId.All(c => char.IsAsciiHexDigitLower(c)) ||
                http.Request.Query.Keys.Any(k => k != "workspaceId"))
            { http.Response.StatusCode = 404; return; }
            var viewer = broker!.Attach(scope.OwnerUserId, scope.WorkspaceId, tabId);
            if (viewer is null) { http.Response.StatusCode = 404; return; }
            if (!http.WebSockets.IsWebSocketRequest)
            {
                broker.Detach(viewer); http.Response.StatusCode = 400; return;
            }
            await VisualFrameSocket.RunAsync(http, broker, viewer, Authorized, lifetime.ApplicationStopping);
        });
    }

    private static bool Available(HttpContext http, SyntheticVisualSocketBroker? broker,
        VisualSessionEndpoints.VisualScope scope)
    {
        var services = http.RequestServices;
        var config = services.GetRequiredService<IConfiguration>();
        // Native/in-process fixture clients only: never expose a loopback anonymous viewer to browser origins.
        return !http.Request.Headers.ContainsKey("Origin") &&
            http.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer) &&
            broker?.Enabled == true && services.GetRequiredService<IHostEnvironment>().IsEnvironment(SyntheticEnvironment) &&
            bool.TryParse(config["Visual:SyntheticSocketsEnabled"], out var synthetic) && synthetic &&
            bool.TryParse(config["Visual:Enabled"], out var enabled) && enabled &&
            VisualSessionEndpoints.HasGrant(http, scope);
    }
}
