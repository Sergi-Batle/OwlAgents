using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Server;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Services;
using OwlAgents.Core.Audit;
using OwlAgents.Mcp.Infrastructure;
using OwlAgents.Mcp.Mcp;

namespace OwlAgents.Mcp.Cloud;

internal static class CloudHttpServer
{
    internal const int MaximumBodyBytes = 256 * 1024;
    private const string Policy = "owl-cloud";
    private const string KeyScheme = "owl-key";
    private const string JwtScheme = "owl-oauth";
    internal const string HttpLogCategory = "OwlAgents.Mcp.Cloud.Http";

    // Tests supply a fake backend and a local signing-key configuration. Production always
    // uses the normal backend client and the external IdP's HTTPS discovery/JWKS.
    internal static WebApplication Build(CloudOptions cloud, OwlOptions backend, IOwlApiClient? api = null,
        Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], EnvironmentName = "Production", ApplicationName = typeof(Program).Assembly.FullName
        });
        // No ASPNETCORE_URLS, forwarded-header auto-configuration, appsettings or command-line
        // Kestrel endpoints can add a public listener. The only binding is explicit loopback.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Configure(new ConfigurationBuilder().Build());
            kestrel.Listen(IPAddress.Loopback, cloud.Port);
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaximumBodyBytes;
            kestrel.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        // Tool prompts, arguments/results and authentication payloads must not become logs.
        builder.Logging.AddFilter("ModelContextProtocol", LogLevel.None);
        builder.Logging.AddFilter(HttpLogCategory, LogLevel.Information);
        builder.Services.PostConfigure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.None);

        builder.Services.AddSingleton(cloud);
        builder.Services.AddSingleton(backend with
        {
            ApiTimeout = TimeSpan.FromSeconds(Math.Min(backend.ApiTimeout.TotalSeconds, cloud.FullAccess ? 90 : 10)),
            AgentStartConfirmation = TimeSpan.FromSeconds(Math.Min(backend.AgentStartConfirmation.TotalSeconds, cloud.WaitSeconds)),
            AgentPollInterval = TimeSpan.FromMilliseconds(Math.Max(backend.AgentPollInterval.TotalMilliseconds, 1000))
        });
        builder.Services.AddSingleton<OwlApiClient>();
        builder.Services.AddScoped<CloudApiClient>(sp => new CloudApiClient(cloud, api ?? sp.GetRequiredService<OwlApiClient>()));
        if (cloud.FullAccess)
            builder.Services.AddSingleton<IOwlApiClient>(sp => api ?? sp.GetRequiredService<OwlApiClient>());
        else
            builder.Services.AddScoped<IOwlApiClient>(sp => sp.GetRequiredService<CloudApiClient>());
        builder.Services.AddSingleton<IHostIdentity>(HostIdentity.Current);
        builder.Services.AddScoped<OwlAgentService>();
        builder.Services.AddScoped<OwlWaitService>();
        // Full-access authenticated HTTP exposes the same functionality as local stdio.
        builder.Services.AddSingleton(cloud.FullAccess ? McpProfileOptions.FromEnvironment() : new McpProfileOptions("unavailable", "unavailable", "unavailable"));
        builder.Services.AddSingleton<McpProfileService>();
        builder.Services.AddSingleton(cloud.FullAccess ? AuditOptions.FromEnvironment(CloudOptions.DefaultAuditResponseBytes) : new AuditOptions("unavailable", null));
        builder.Services.AddSingleton<AuditService>();
        var toolPolicy = new CloudToolPolicy(cloud);
        builder.Services.AddMcpServer(Program.ConfigureServerInfo)
            .WithHttpTransport(transport => transport.Stateless = true)
            .WithTools<OwlTools>(Program.ToolJsonOptions)
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => (context, ct) => toolPolicy.Invoke(context, next, ct)))
            .WithMessageFilters(filters => filters.AddOutgoingFilter(next => (context, ct) => toolPolicy.AddWireMetadata(context, next, ct)));
        Program.OrderTools(builder.Services, tool =>
        {
            if (!cloud.FullAccess && !CloudToolPolicy.Arguments.ContainsKey(tool.ProtocolTool.Name)) return false;
            toolPolicy.ConfigureTool(tool);
            return true;
        });

        var authentication = builder.Services.AddAuthentication(Policy)
            .AddScheme<AuthenticationSchemeOptions, CloudBearerHandler>(KeyScheme, _ => { });
        if (cloud.AuthMode == "oauth")
        {
            authentication.AddPolicyScheme(Policy, Policy, options => options.ForwardDefaultSelector = context =>
                cloud.MatchesBearer(context.Request.Headers.Authorization.ToString()) ? KeyScheme : JwtScheme);
            authentication.AddJwtBearer(JwtScheme, options =>
            {
                options.Authority = cloud.Authority;
                options.RequireHttpsMetadata = true;
                options.BackchannelTimeout = TimeSpan.FromSeconds(10);
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true, ValidIssuer = cloud.Authority,
                    IssuerValidator = (issuer, _, _) => issuer == cloud.Authority ? issuer
                        : throw new SecurityTokenInvalidIssuerException("Unexpected token issuer."),
                    ValidateAudience = true, ValidAudience = cloud.Resource,
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    RequireSignedTokens = true, ValidateIssuerSigningKey = true,
                    RequireExpirationTime = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(30),
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.EcdsaSha256]
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        var scopes = context.Principal!.FindAll("scope").Concat(context.Principal.FindAll("scp"))
                            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                        var subjects = context.Principal.FindAll("sub").ToArray();
                        if (subjects.Length != 1 || subjects[0].Value != cloud.Subject || !scopes.Contains(cloud.Scope, StringComparer.Ordinal))
                            context.Fail("Caller or scope is not allowed.");
                        return Task.CompletedTask;
                    },
                    OnChallenge = context =>
                    {
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.Headers.WWWAuthenticate = cloud.Challenge;
                        return Task.CompletedTask;
                    }
                };
            });
        }
        else authentication.AddPolicyScheme(Policy, Policy, options => options.ForwardDefault = KeyScheme);
        builder.Services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy.RequireAuthenticatedUser()));
        builder.Services.AddCors(options => options.AddPolicy(Policy, policy => policy
            .WithOrigins(cloud.Origins.ToArray())
            .WithMethods("GET", "HEAD", "POST", "DELETE")
            .WithHeaders("Content-Type", "Authorization", "MCP-Protocol-Version", "Mcp-Session-Id", "MCP-Method", "MCP-Name")
            .WithExposedHeaders("WWW-Authenticate", "Mcp-Session-Id")));
        // No rate/concurrency/process cap: release work by ownership instead.
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.Urls.Clear();
        app.Urls.Add($"http://127.0.0.1:{cloud.Port}");
        var httpLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(HttpLogCategory);
        app.Use(async (context, next) =>
        {
            try { await next(context); }
            finally
            {
                // Fixed routes, origin authorities and known client product names only:
                // never query strings, credentials, tool payloads or arbitrary header contents.
                var path = context.Request.Path.Value;
                var route = path is "/mcp" or "/health" or "/.well-known/oauth-protected-resource" or
                    "/.well-known/oauth-protected-resource/mcp" or "/.well-known/oauth-authorization-server" or
                    "/.well-known/openid-configuration" ? path : "<other>";
                var host = context.Request.Host.Host;
                httpLog.LogInformation("Cloud HTTP timestamp={Timestamp:O} method={Method} route={Route} host={Host} origin={Origin} status={Status} peer={Peer} userAgent={UserAgent}",
                    DateTimeOffset.UtcNow, context.Request.Method, route, cloud.Hosts.Contains(host) ? host : "<rejected>",
                    LogOrigin(context.Request.Headers.Origin.ToString()), context.Response.StatusCode,
                    context.Connection.RemoteIpAddress?.ToString() ?? "<absent>",
                    LogUserAgent(context.Request.Headers.UserAgent.ToString()));
            }
        });
        app.Use(async (context, next) =>
        {
            if (!cloud.Hosts.Contains(context.Request.Host.Host))
            { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
            var origin = context.Request.Headers.Origin;
            if (origin.Count > 0 && (origin.Count != 1 || !cloud.Origins.Contains(origin.ToString())))
            { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
            if (context.Request.ContentLength > MaximumBodyBytes)
            { context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge; return; }
            var original = context.RequestAborted;
            // Transport silence/disconnection does not prove abandonment. Backend
            // jobs remain independently owned. Explicit MCP cancellation still has
            // its own request token; a host stop is the only transport-wide signal.
            context.RequestAborted = context.RequestServices.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping;
            try { await next(context); }
            finally { context.RequestAborted = original; }
        });
        app.UseCors(Policy);
        app.Use(async (context, next) =>
        {
            // Unknown discovery documents belong to the external authority, not this
            // resource server. Return 404 before JWT processing or an OAuth challenge.
            if (context.Request.Path.StartsWithSegments("/.well-known", StringComparison.Ordinal) &&
                !(cloud.AuthMode == "oauth" && IsResourceMetadataPath(context.Request.Path)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });
        // Health is intentionally before authentication: no JWT parsing or IdP I/O, even
        // with an invalid Authorization header. Host/Origin checks still apply.
        app.Use(async (context, next) =>
        {
            if (context.Request.Method == "GET" && context.Request.Path == "/health")
            {
                await context.Response.WriteAsJsonAsync(new { version = HostVersion.Version, commit = HostVersion.Commit,
                    startedAt = HostVersion.StartedAt }, Program.StructuredOutputJsonOptions, context.RequestAborted);
                return;
            }
            await next(context);
        });
        app.UseAuthentication();
        app.Use(async (context, next) =>
        {
            var metadata = cloud.AuthMode == "oauth" && context.Request.Method is "GET" or "HEAD" &&
                IsResourceMetadataPath(context.Request.Path);
            if (!metadata && context.User.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = cloud.Challenge;
                // Preserve endpoint-level 401 enforcement and also provide ChatGPT's tool-level
                // linking signal on rejected tools/call requests. No tool or backend is invoked.
                if (context.Request.Method == "POST" && context.Request.Path == "/mcp" &&
                    context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
                {
                    try
                    {
                        using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                        readDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                        using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: readDeadline.Token);
                        if (document.RootElement.ValueKind == JsonValueKind.Object &&
                            document.RootElement.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String && method.GetString() == "tools/call" &&
                            document.RootElement.TryGetProperty("id", out var id))
                            await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result = CloudToolPolicy.AuthenticationRequired(cloud) },
                                Program.StructuredOutputJsonOptions, context.RequestAborted);
                    }
                    catch (Exception ex) when (ex is JsonException or BadHttpRequestException or OperationCanceledException) { }
                }
                return;
            }
            await next(context);
        });
        app.UseAuthorization();
        if (cloud.AuthMode == "oauth")
        {
            object Metadata() => new
            {
                resource = cloud.Resource, authorization_servers = new[] { cloud.Authority },
                scopes_supported = new[] { cloud.Scope }, bearer_methods_supported = new[] { "header" }
            };
            app.MapMethods("/.well-known/oauth-protected-resource", ["GET", "HEAD"], Metadata).AllowAnonymous();
            app.MapMethods("/.well-known/oauth-protected-resource/mcp", ["GET", "HEAD"], Metadata).AllowAnonymous();
        }
        app.MapMcp("/mcp").RequireAuthorization(Policy);
        return app;
    }

    private static bool IsResourceMetadataPath(PathString path) => path.Value is
        "/.well-known/oauth-protected-resource" or "/.well-known/oauth-protected-resource/mcp";

    private static string LogUserAgent(string userAgent)
    {
        if (userAgent.Length == 0) return "<absent>";
        if (userAgent.Length > 512 || userAgent.Any(c => c is < ' ' or > '~')) return "<invalid>";
        var end = userAgent.IndexOfAny(['/', ' ', '(']);
        var product = (end < 0 ? userAgent : userAgent[..end]).ToLowerInvariant();
        return product switch
        {
            "grok" or "xai" or "chatgpt" or "openai" or "openai-mcp" or "curl" or
            "node" or "undici" or "python-httpx" or "python-requests" or "mozilla" => product,
            _ => "<other>"
        };
    }

    private static string LogOrigin(string origin)
    {
        if (origin.Length == 0) return "<absent>";
        if (origin.Length > 256 || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
            !string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal))
            return "<invalid>";
        return origin;
    }

    private sealed class CloudBearerHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder, CloudOptions cloud) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!cloud.MatchesBearer(Request.Headers.Authorization.ToString()))
                return Task.FromResult(AuthenticateResult.Fail("Invalid cloud credential."));
            var identity = new ClaimsIdentity([new Claim("sub", cloud.Subject ?? "dedicated-cloud-caller")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
