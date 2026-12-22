using System.Security.Cryptography;
using System.Text;
using OwlAgents.Core.Configuration;

namespace OwlAgents.Mcp.Cloud;

// HTTP configuration is deliberately separate from the local CLI/stdio options.
internal sealed class CloudOptions
{
    internal const int DefaultAuditResponseBytes = 100000;
    public int Port { get; init; } = 5082;
    public int WaitSeconds { get; init; } = 20;
    public string BackendOwner { get; init; } = "";
    public bool FullAccess { get; init; }
    public IReadOnlySet<string> WorkspaceIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<int> AgentIds { get; init; } = new HashSet<int>();
    public IReadOnlySet<string> Origins { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> Hosts { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public byte[]? BearerHash { get; init; }
    public string AuthMode { get; init; } = "bearer";
    public string? Authority { get; init; }
    public string? Resource { get; init; }
    public string Scope { get; init; } = "owlagents";
    public string? Subject { get; init; }
    public string MetadataUrl => new Uri(new Uri(Resource!), "/.well-known/oauth-protected-resource/mcp").AbsoluteUri;
    public string Challenge => AuthMode == "oauth"
        ? $"Bearer resource_metadata=\"{MetadataUrl}\", scope=\"{Scope}\""
        : "Bearer";

    internal static string Transport(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "stdio" => "stdio",
        "http" => "http",
        _ => throw new InvalidOperationException("OWLAGENTS_MCP_TRANSPORT must be stdio or http.")
    };

    public static CloudOptions FromEnvironment(OwlOptions backend, Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        string? Read(string suffix) => read("OWLAGENTS_MCP_" + suffix)?.Trim();
        string Required(string suffix) => Read(suffix) is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"OWLAGENTS_MCP_{suffix} is required for HTTP.");
        int Number(string suffix, int fallback, int min, int max) => Read(suffix) is not { Length: > 0 } raw
            ? fallback : int.TryParse(raw, out var value) && value >= min && value <= max ? value
            : throw new InvalidOperationException($"OWLAGENTS_MCP_{suffix} must be {min}..{max}.");
        static string[] Split(string value) => value.Split(',', StringSplitOptions.TrimEntries);

        if (string.IsNullOrWhiteSpace(backend.ApiKey))
            throw new InvalidOperationException("HTTP requires a dedicated OWLAGENTS_API_KEY and an authenticated backend owner.");
        var mode = Read("AUTH_MODE") ?? "bearer";
        if (mode is not ("bearer" or "oauth"))
            throw new InvalidOperationException("OWLAGENTS_MCP_AUTH_MODE must be bearer or oauth.");
        var token = Read("BEARER_TOKEN");
        if (mode == "bearer" && string.IsNullOrEmpty(token))
            throw new InvalidOperationException("OWLAGENTS_MCP_BEARER_TOKEN is required for bearer HTTP.");
        byte[]? hash = null;
        if (!string.IsNullOrEmpty(token))
        {
            if (token.Length is < 32 or > 4096 || token.Any(c => c <= ' ' || c > '~'))
                throw new InvalidOperationException("OWLAGENTS_MCP_BEARER_TOKEN must contain 32..4096 visible ASCII characters without whitespace.");
            hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            if (CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(Encoding.UTF8.GetBytes(backend.ApiKey))))
                throw new InvalidOperationException("MCP bearer token and backend API key must be different.");
        }
        var fullAccess = string.Equals(Read("FULL_ACCESS"), "true", StringComparison.OrdinalIgnoreCase);
        if (fullAccess && (mode != "oauth" || !backend.ApiBaseUrl.IsLoopback || backend.ApiBaseUrl.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException("Full access requires OAuth with the backend bound to loopback.");
        var workspaces = fullAccess ? Array.Empty<string>() : Split(Required("ALLOWED_WORKSPACE_IDS"));
        if (!fullAccess && workspaces.Any(id => id.Length is < 1 or > 128 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
            throw new InvalidOperationException("ALLOWED_WORKSPACE_IDS must contain explicit IDs, without wildcards or empty entries.");
        var agents = fullAccess ? Array.Empty<string>() : Split(Required("ALLOWED_AGENT_IDS"));
        if (!fullAccess && agents.Any(id => !int.TryParse(id, out var number) || number <= 0))
            throw new InvalidOperationException("ALLOWED_AGENT_IDS must contain positive agentConfigID values.");
        var owner = Required("BACKEND_OWNER");
        if (!fullAccess && string.Equals(owner, "owl", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("HTTP requires a dedicated backend owner instead of the historical shared owner.");
        var port = Number("HTTP_PORT", 5082, 1, 65535);
        var origins = new HashSet<string>(StringComparer.Ordinal)
        {
            $"http://localhost:{port}", $"http://127.0.0.1:{port}"
        };
        foreach (var origin in Split(Read("ALLOWED_ORIGINS") ?? "" ).Where(value => value.Length > 0))
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 ||
                uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
                !string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal))
                throw new InvalidOperationException("ALLOWED_ORIGINS must contain exact origins (scheme://host[:port]), without a trailing slash.");
            origins.Add(origin);
        }
        var resource = mode == "oauth" ? HttpsUrl(Required("OAUTH_RESOURCE"), "OAUTH_RESOURCE") : null;
        if (resource is not null && new Uri(resource).AbsolutePath != "/mcp")
            throw new InvalidOperationException("OAUTH_RESOURCE must be the externally reachable HTTPS URL ending in /mcp.");
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1" };
        if (resource is not null) hosts.Add(new Uri(resource).Host);
        foreach (var host in Split(Read("ALLOWED_HOSTS") ?? "").Where(value => value.Length > 0))
        {
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Contains('*'))
                throw new InvalidOperationException("ALLOWED_HOSTS must contain exact host names without ports or wildcards.");
            hosts.Add(host);
        }
        var scope = Read("OAUTH_SCOPE") ?? "owlagents";
        if (scope.Length == 0 || scope.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (':' or '_' or '-' or '.')))
            throw new InvalidOperationException("OAUTH_SCOPE must be one explicit scope name.");
        return new CloudOptions
        {
            // Accept legacy settings (1800/7200) without preventing startup, but never keep
            // a cloud HTTP request open past 25s. Stdio stays on its independent 7200s budget.
            Port = port, WaitSeconds = Math.Min(Number("MAX_WAIT_SECONDS", 20, 1, 7200), 25),
            BackendOwner = owner, FullAccess = fullAccess, WorkspaceIds = workspaces.ToHashSet(StringComparer.Ordinal),
            AgentIds = agents.Select(int.Parse).ToHashSet(), Origins = origins, Hosts = hosts,
            BearerHash = hash, AuthMode = mode, Resource = resource, Scope = scope,
            Authority = mode == "oauth" ? HttpsUrl(Required("OAUTH_AUTHORITY"), "OAUTH_AUTHORITY") : null,
            Subject = mode == "oauth" ? Required("OAUTH_SUBJECT") : null
        };
    }

    private static string HttpsUrl(string value, string name)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException($"OWLAGENTS_MCP_{name} must be an absolute HTTPS URL without credentials, query or fragment.");
        return value;
    }

    public bool MatchesBearer(string? authorization)
    {
        if (BearerHash is null || authorization is null || authorization.Length > 4103 ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        return CryptographicOperations.FixedTimeEquals(BearerHash,
            SHA256.HashData(Encoding.UTF8.GetBytes(authorization[7..])));
    }

    public void RequireWorkspace(string? id)
    {
        if (id is null || !WorkspaceIds.Contains(id)) throw new CloudAccessException("Workspace is not allowed.");
    }

    public static void ValidateRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (path != path.Trim() || Path.IsPathRooted(path) || path.Any(c => c is ':' or '%' || char.IsControl(c)) ||
            path.Split('/', '\\').Any(part => part is ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new CloudAccessException("relativePath must stay inside the workspace without traversal or special path syntax.");
    }
}

internal sealed class CloudAccessException(string message) : Exception(message);
