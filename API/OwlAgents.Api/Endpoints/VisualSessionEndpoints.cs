using OwlAgents.Api.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.Api.Endpoints;

/// <summary>
/// Read-only metadata adapter. Mapping routes does not register a manager, start a worker,
/// enable capture, install WebSockets or connect to a browser. P0 remains NO-GO by default.
/// </summary>
public static class VisualSessionEndpoints
{
    private static readonly Guid DisabledGeneration = Guid.NewGuid();
    public static void MapVisualSessionEndpoints(this WebApplication app)
    {
        var visual = app.MapGroup("/api/v1/agents/visual")
            .RequireAuthorization(AgentSessionEndpoints.PolicyName)
            .RequireAuthorization(policy => policy.RequireAuthenticatedUser()
                .RequireAssertion(context => VisualMetadataAccess.HasIdentity(context.User)))
            .WithTags("agents-visual");

        visual.MapGet("/health", (HttpContext http, IAgentCallerContext caller) =>
        {
            NoStore(http);
            var snapshot = ReadSnapshot(http, caller);
            return Results.Ok(new
            {
                schema = VisualContract.Schema,
                snapshot.Enabled,
                snapshot.ServerGeneration,
                snapshot.Version,
                readOnly = true,
                metadataOnly = true,
                workers = snapshot.Workers.Count,
                capture = new VisualCapture(),
                framesEnabled = false,
                ingestEnabled = false
            });
        }).WithMetadata(VisualReadOnlyAuthentication.Instance);
        visual.MapGet("/sessions", (HttpContext http, IAgentCallerContext caller) =>
        {
            NoStore(http);
            return Results.Ok(PublicSnapshot(ReadSnapshot(http, caller)));
        }).WithMetadata(VisualReadOnlyAuthentication.Instance);
        visual.MapGet("/events", (HttpContext http, IAgentCallerContext caller,
            IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            var scope = ResolveScope(http, caller);
            return VisualSessionEventsStream.WriteAsync(http, Manager(http, scope), scope, lifetime, ct);
        }).WithMetadata(VisualReadOnlyAuthentication.Instance);

        // Deliberately NO frames, ingest, intervention or mutation routes. Unknown/foreign
        // resources are indistinguishable (404), including WebSocket upgrade requests.
    }

    // Selection is not authority: only one nonempty opaque workspaceId query value is accepted.
    // Absent selector retains the configured default. Invalid/denied selectors NEVER fall back.
    // Capture the server caller once; body, headers and owner query parameters are not authority.
    internal readonly record struct VisualScope(string OwnerUserId, string WorkspaceId);

    internal static VisualScope ResolveScope(HttpContext http, IAgentCallerContext caller)
    {
        var owner = caller.OwnerUserId;
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        var workspace = http.Request.Query.TryGetValue("workspaceId", out var selected)
            ? selected.Count == 1 ? Opaque(selected[0]) : null
            : Opaque(config["Visual:WorkspaceId"]);
        var scope = new VisualScope(owner, workspace ?? "");
        return VisualMetadataAccess.Matches(http, caller, owner) && HasGrant(http, scope) ? scope : new(owner, "");
    }

    internal static bool HasGrant(HttpContext http, VisualScope scope)
    {
        if (!VisualMetadataAccess.Matches(http, http.RequestServices.GetService<IAgentCallerContext>(), scope.OwnerUserId) ||
            Opaque(scope.WorkspaceId) is null) return false;
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        // IConfiguration paths are case-insensitive, CORE workspace identities are ordinal.
        // Match the actual configured key, not a case-folded alias granting another CORE scope.
        var workspace = config.GetSection("Visual:Workspaces").GetChildren()
            .SingleOrDefault(section => string.Equals(section.Key, scope.WorkspaceId, StringComparison.Ordinal));
        return workspace?.GetSection("Owners").GetChildren().Any(grant =>
            string.Equals(grant.Value, scope.OwnerUserId, StringComparison.Ordinal)) == true;
    }

    internal static IVisualSessionManager? Manager(HttpContext http, VisualScope scope)
        => bool.TryParse(http.RequestServices.GetRequiredService<IConfiguration>()["Visual:Enabled"], out var enabled)
            && enabled && HasGrant(http, scope) ? http.RequestServices.GetService<IVisualSessionManager>() : null;

    internal static VisualScopedSessionsSnapshot ReadSnapshot(HttpContext http, IAgentCallerContext caller)
    {
        var scope = ResolveScope(http, caller);
        return ReadScopedSnapshot(scope, Manager(http, scope));
    }

    internal static bool IsCurrent(HttpContext http, VisualScope scope, IVisualSessionManager? expected)
        => expected is not null && ReferenceEquals(Manager(http, scope), expected);

    // A wrong/global adapter must not serialize a foreign envelope or run even if a client
    // would later reject it. CORE scoped reads remain the authoritative source; no adoption/filtering.
    internal static VisualScopedSessionsSnapshot ReadScopedSnapshot(VisualScope scope, IVisualSessionManager? manager)
    {
        var snapshot = manager?.SnapshotScoped(scope.OwnerUserId, scope.WorkspaceId);
        if (snapshot is null || !VisualMetadataProjection.Accepts(snapshot, scope.OwnerUserId, scope.WorkspaceId))
            return DisabledSnapshot(scope.OwnerUserId, scope.WorkspaceId);
        return snapshot;
    }

    internal static VisualScopedSessionsSnapshot DisabledSnapshot(string owner, string workspace)
        => new(VisualContract.Schema, owner, workspace, DisabledGeneration, 0, false, [], [], [], []);

    internal static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    // Explicit output allowlist: a future CORE field (title, URL, token, CDP endpoint,
    // journal text...) must not silently become public through reflection serialization.
    internal static object PublicSnapshot(VisualScopedSessionsSnapshot snapshot) => new
    {
        snapshot.Schema,
        snapshot.OwnerUserId,
        snapshot.WorkspaceId,
        snapshot.ServerGeneration,
        snapshot.Version,
        snapshot.Enabled,
        workers = snapshot.Workers.Select(worker => new
        {
            worker.WorkerId,
            runtimeKind = Allowed(worker.RuntimeKind, "synthetic", "windows-headless-chromium", "wsl-xvfb-chromium", "windows-brave-attach-debug"),
            browserName = Allowed(worker.BrowserName, "synthetic", "Chromium", "Brave", "chromium", "brave"),
            browserEpoch = Opaque(worker.BrowserEpoch),
            state = Allowed(worker.State, "Opening", "Open", "Preserved", "Closed", "Crashed"),
            worker.CreatedAt,
            worker.Version
        }).ToArray(),
        runs = snapshot.Runs.Select(run => new
        {
            run.RunId, run.WorkerId, run.OwnerUserId, run.WorkspaceId,
            browserEpoch = Opaque(run.BrowserEpoch),
            run.Status, run.Reason, run.ReasonCode, run.StartedAt, run.EndedAt, run.Version
        }).ToArray(),
        windows = snapshot.Windows.Select(window => new
        {
            window.WindowId, window.WorkerId, window.Composited,
            activeTabId = Opaque(window.ActiveTabId), window.Version
        }).ToArray(),
        tabs = snapshot.Tabs.Select(tab => new
        {
            tabId = Opaque(tab.TabId), tab.RunId, tab.WindowId,
            targetId = Opaque(tab.TargetId), browserContextId = Opaque(tab.BrowserContextId),
            browserEpoch = Opaque(tab.BrowserEpoch),
            safeRoute = Allowed(tab.SafeRoute, "dashboard", "properties", "bookings", "tasklist", "userlist", "login", "public_root"),
            tab.Status,
            tab.Role,
            streamState = "DENIED_CAPTURE",
            tab.Readiness,
            focus = new { tab.Focus.Visible, tab.Focus.HasFocus },
            capture = new VisualCapture(),
            tab.Version
        }).ToArray()
    };

    private static string? Allowed(string? value, params string[] allowed)
        => value is not null && allowed.Contains(value, StringComparer.Ordinal) ? value : null;

    private static string? Opaque(string? value)
        => value is { Length: >= 1 and <= 96 } && value.All(c =>
            c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_') ? value : null;
}
