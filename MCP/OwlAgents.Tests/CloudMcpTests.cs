using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Models;
using OwlAgents.Mcp.Cloud;
using OwlAgents.Mcp.Infrastructure;

namespace OwlAgents.Tests;

public sealed class CloudMcpTests
{
    [Fact(Timeout = 30_000)]
    public async Task RealSdkStreamableHttpClientCanDiscoverAndCallWithoutSessionAffinity()
    {
        await using var server = await Server.Start();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(server.Http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Server.Bearer }
        });
        await using var client = await McpClient.CreateAsync(transport);
        Assert.Equal(OwlToolOrder.Names.Where(CloudToolPolicy.Arguments.ContainsKey), (await client.ListToolsAsync()).Select(tool => tool.Name));
        var result = await client.CallToolAsync("owl_agent_list", new Dictionary<string, object?> { ["includePrompts"] = false });
        Assert.NotEqual(true, result.IsError);
        Assert.Equal(1, result.StructuredContent!.Value.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task FullAccessAuthenticatedHttpSeesHistoricalLocalSessionsAndAllToolsWithoutStartingAgents()
    {
        await using var server = await Server.Start(oauth: true, fullAccess: true);
        server.Sessions["local-session"] = server.Session("local-session") with
        {
            OwnerUserId = "owl", WorkspaceId = null, Provider = "pi", LlmTypeID = 444
        };
        server.Rows["local-session"] = [server.Row("local-session", 1, "agent", "local history")];
        var listed = await server.Rpc("tools/list", new { }, server.Token());
        var names = listed.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Equal(OwlToolOrder.Names, names.Select(name => name!).ToArray());
        Assert.Contains("owl_agent_model", names);
        Assert.Contains("owl_mcp_profiles", names);
        Assert.Contains("owl_audit_sessions", names);

        var sessions = await server.Tool("owl_agent_sessions", new { includeCompleted = true, limit = 50 }, server.Token());
        var returned = sessions.GetProperty("structuredContent").GetProperty("sessions").EnumerateArray().ToArray();
        Assert.Contains(returned, row => row.GetProperty("internalSessionId").GetString() == "local-session");
        var output = await server.Tool("owl_agent_output",
            new { internalSessionId = "local-session", maxLines = 10, waitSeconds = 0 }, server.Token());
        Assert.Contains("local history", output.GetRawText());
        Assert.Empty(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
        Assert.Empty(server.Api.BodiesOf<SendSessionMessageRq>("api/v1/agents/sessions/send"));
        Assert.Empty(server.Api.BodiesOf<StopSessionRq>("api/v1/agents/sessions/stop"));
    }
    [Fact]
    public async Task FullAccessResumeToolDispatchesToExistingStoppedSessionOnly()
    {
        await using var server = await Server.Start(oauth: true, fullAccess: true);
        server.Sessions["old-native"] = server.Session("old-native") with
        {
            Status = AgentSessionStatus.Stopped, ExternalSessionId = "provider-original-thread",
            OwnerUserId = "owl"
        };
        var result = await server.Tool("owl_agent_resume", new
        {
            internalSessionId = "old-native", message = "resume existing conversation",
            idempotencyKey = "resume-attempt-one", waitSeconds = 0
        }, server.Token());
        Assert.False(result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True);
        Assert.Equal("old-native",
            result.GetProperty("structuredContent").GetProperty("internalSessionId").GetString());
        var sent = Assert.Single(server.Api.BodiesOf<SendSessionMessageRq>("api/v1/agents/sessions/send"));
        Assert.Equal("old-native", sent.InternalSessionId);
        Assert.Equal("turn", sent.Kind);
        Assert.Equal("resume-attempt-one", sent.IdempotencyKey);
        Assert.Empty(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableWaitToolsRegisterRecoverAndCancelWithoutTouchingAgentSessions(bool fullAccess)
    {
        await using var server = await Server.Start(oauth: true, fullAccess: fullAccess, waitSeconds: 20);
        var watch = new AgentWaitData(WaitId: "watch-1", Status: "completed", IsTerminal: true,
            Members: [new AgentWaitMemberData(MemberId: "s1", InternalSessionId: "s1",
                AnchorSeq: 5, LastObservedSeq: 12, ProgressSeen: true, State: "completed")]);
        server.Api.Respond<RegisterAgentWaitRq>("api/v1/agents/waits/register",
            _ => new RegisterAgentWaitResult(watch, Created: true));
        server.Api.Respond<GetAgentWaitResultRq>("api/v1/agents/waits/result", request =>
            new AgentWaitResult(watch,
                request.AfterEventId < 7 ? [new AgentWaitEventData(EventId: 7,
                    MemberId: "s1", InternalSessionId: "s1", Type: "completed")] : [],
                NextEventId: Math.Max(7, request.AfterEventId)));
        server.Api.Respond<CancelAgentWaitRq>("api/v1/agents/waits/cancel",
            _ => new CancelAgentWaitResult(watch, Cancelled: false));

        var registered = await server.Tool("owl_agent_wait_register",
            new { members = new[] { new { internalSessionId = "s1", memberId = "s1", afterSeq = 5 } },
                idempotencyKey = "stable-wait", clientKind = "chatgpt" }, server.Token());
        Assert.Equal("watch-1", registered.GetProperty("structuredContent").GetProperty("wait").GetProperty("waitId").GetString());

        var result = await server.Tool("owl_agent_wait_result",
            new { waitId = "watch-1", afterEventId = 0, waitSeconds = 0 }, server.Token());
        Assert.Equal(7, result.GetProperty("structuredContent").GetProperty("nextEventId").GetInt64());
        Assert.False(result.GetProperty("structuredContent").GetProperty("timedOut").GetBoolean());

        var replay = await server.Tool("owl_agent_wait_result",
            new { waitId = "watch-1", afterEventId = 0, waitSeconds = 0 }, server.Token());
        Assert.Equal(7, replay.GetProperty("structuredContent").GetProperty("nextEventId").GetInt64());

        var cancellation = await server.Tool("owl_agent_wait_cancel", new { waitId = "watch-1" }, server.Token());
        Assert.False(cancellation.GetProperty("structuredContent").GetProperty("cancelled").GetBoolean());

        var input = Assert.Single(server.Api.BodiesOf<RegisterAgentWaitRq>("api/v1/agents/waits/register"));
        Assert.Equal("stable-wait", input.IdempotencyKey);
        Assert.Equal(5, Assert.Single(input.Members).AfterSeq);
        Assert.Empty(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
        Assert.Empty(server.Api.BodiesOf<SendSessionMessageRq>("api/v1/agents/sessions/send"));
        Assert.Empty(server.Api.BodiesOf<StopSessionRq>("api/v1/agents/sessions/stop"));
    }

    [Fact]
    public async Task RestrictedCloudCannotRegisterWaitForDisallowedWorkspace()
    {
        await using var server = await Server.Start(waitSeconds: 20);
        server.Sessions["foreign"] = server.Session("foreign") with { WorkspaceId = "w2" };
        var result = await server.Tool("owl_agent_wait_register",
            new { members = new[] { new { internalSessionId = "foreign", afterSeq = 0 } } });
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Empty(server.Api.BodiesOf<RegisterAgentWaitRq>("api/v1/agents/waits/register"));
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task HttpInitializesStatelessListsOrderedWhitelistAndCallsTools(string protocol)
    {
        await using var server = await Server.Start();
        if (protocol == "2025-11-25")
        {
            var initialized = await server.Rpc("initialize", new { protocolVersion = protocol, capabilities = new { }, clientInfo = new { name = "local-test", version = "1" } }, protocol: protocol);
            Assert.Equal(protocol, initialized.GetProperty("result").GetProperty("protocolVersion").GetString());
            var version = initialized.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString();
            Assert.Equal(HostVersion.Version, version);
            Assert.Contains(HostVersion.Commit, version!);
            Assert.False(initialized.GetProperty("result").GetProperty("capabilities").TryGetProperty("tasks", out _));
        }
        // July 2026 uses per-request metadata instead of an initialize handshake.
        var listed = await server.Rpc("tools/list", new { }, protocol: protocol);
        var tools = listed.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(OwlToolOrder.Names.Where(CloudToolPolicy.Arguments.ContainsKey), tools.Select(tool => tool.GetProperty("name").GetString()));
        Assert.Equal(22, tools.Length);
        var start = tools.Single(tool => tool.GetProperty("name").GetString() == "owl_agent_start");
        Assert.False(start.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("repo", out _));
        Assert.Contains("workspaceId", start.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        var call = await server.Tool("owl_agent_list", new { includePrompts = false }, protocol: protocol);
        Assert.Equal(1, call.GetProperty("structuredContent").GetProperty("count").GetInt32());
        Assert.Equal("solcodex", call.GetProperty("structuredContent").GetProperty("agents")[0].GetProperty("name").GetString());
        Assert.DoesNotContain(server.Api.Calls, c => c.Path.Contains("prompts"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthIsAnonymousAndReturnsOnlyBuildIdentityWithoutOAuthProcessing(bool oauth)
    {
        await using var server = await Server.Start(oauth: oauth);
        DateTimeOffset? startedAt = null;
        foreach (var token in new string?[] { null, "not-a-jwt" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            using var response = await server.Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(response.Headers.WwwAuthenticate);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "commit", "startedAt", "version" }, json.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(HostVersion.Version, json.RootElement.GetProperty("version").GetString());
            Assert.Equal(HostVersion.Commit, json.RootElement.GetProperty("commit").GetString());
            var time = json.RootElement.GetProperty("startedAt").GetDateTimeOffset();
            Assert.Equal(TimeSpan.Zero, time.Offset);
            Assert.True(time <= DateTimeOffset.UtcNow);
            if (startedAt is not null) Assert.Equal(startedAt, time);
            startedAt = time;
        }
        Assert.Empty(server.Api.Calls);
    }

    [Theory]
    [InlineData("Host", "rebound.attacker.example", HttpStatusCode.BadRequest)]
    [InlineData("Origin", "https://attacker.example", HttpStatusCode.Forbidden)]
    public async Task AnonymousHealthStillEnforcesHostAndOrigin(string header, string value, HttpStatusCode expected)
    {
        await using var server = await Server.Start(oauth: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add(header, value);
        using var response = await server.Http.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(server.Api.Calls);
    }

    [Fact]
    public async Task HealthDoesNotMakeOtherPathsOrMethodsAnonymous()
    {
        await using var server = await Server.Start(oauth: true);
        foreach (var path in new[] { "/health/", "/version", "/mcp" })
        {
            using var response = await server.Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        using var post = await server.Http.PostAsync("/health", null);
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/mcp")]
    [InlineData("POST", "/mcp")]
    [InlineData("DELETE", "/mcp")]
    [InlineData("OPTIONS", "/mcp")]
    [InlineData("POST", "/mcp/")]
    [InlineData("GET", "/mcp/sse")]
    [InlineData("POST", "/mcp/message")]
    public async Task EveryMcpRouteAndVerbRequiresAuthentication(string method, string path)
    {
        await using var server = await Server.Start();
        foreach (var token in new string?[] { null, "invalid", "backend-test-key-distinct-00000000" })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            using var response = await server.Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
        }
        Assert.Empty(server.Api.Calls);
    }

    [Theory]
    [InlineData("https://attacker.example")]
    [InlineData("null")]
    [InlineData("http://localhost:5082/")]
    [InlineData("http://localhost:5082.attacker.example")]
    public async Task ExactOriginsAreEnforcedEvenWithValidBearer(string origin)
    {
        await using var server = await Server.Start();
        using var request = server.Request("tools/list", new { });
        request.Headers.Add("Origin", origin);
        request.Headers.Add("X-Forwarded-Host", "localhost");
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await server.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(server.Api.Calls);
    }

    [Fact]
    public async Task AllowedOrAbsentOriginWorksAndSpoofedHostCannotBypassChecks()
    {
        await using var server = await Server.Start();
        using var allowed = server.Request("tools/list", new { });
        allowed.Headers.Add("Origin", "http://localhost:5082");
        using var good = await server.Http.SendAsync(allowed);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        using var spoofed = server.Request("tools/list", new { });
        spoofed.Headers.Host = "rebound.attacker.example";
        spoofed.Headers.Add("X-Forwarded-Host", "mcp.example");
        using var denied = await server.Http.SendAsync(spoofed);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.All(server.App.Urls, url => Assert.StartsWith("http://127.0.0.1:", url));
    }

    [Theory]
    [InlineData("https://grok.com")]
    [InlineData("https://x.ai")]
    public async Task ConfiguredRemoteOriginCanDiscoverOAuthAndPreflightButStillRequiresAuthentication(string origin)
    {
        await using var server = await Server.Start(oauth: true, remoteOrigin: origin);
        using var metadata = new HttpRequestMessage(HttpMethod.Get, "/.well-known/oauth-protected-resource/mcp");
        metadata.Headers.Add("Origin", origin);
        using var discovered = await server.Http.SendAsync(metadata);
        Assert.Equal(HttpStatusCode.OK, discovered.StatusCode);
        Assert.Equal(origin, Assert.Single(discovered.Headers.GetValues("Access-Control-Allow-Origin")));

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/mcp");
        preflight.Headers.Add("Origin", origin);
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization,content-type,mcp-protocol-version");
        using var permitted = await server.Http.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.NoContent, permitted.StatusCode);
        Assert.Equal(origin, Assert.Single(permitted.Headers.GetValues("Access-Control-Allow-Origin")));

        using var initialize = server.Request("initialize", new
        {
            protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "remote-test", version = "1" }
        });
        initialize.Headers.Authorization = null;
        initialize.Headers.Add("Origin", origin);
        using var unauthorized = await server.Http.SendAsync(initialize);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Contains("resource_metadata", unauthorized.Headers.WwwAuthenticate.ToString());

        using var authenticated = server.Request("tools/list", new { }, server.Token());
        authenticated.Headers.Add("Origin", origin);
        using var listed = await server.Http.SendAsync(authenticated);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);

        using var denied = new HttpRequestMessage(HttpMethod.Options, "/mcp");
        denied.Headers.Add("Origin", origin + ".attacker.example");
        denied.Headers.Add("Access-Control-Request-Method", "POST");
        using var forbidden = await server.Http.SendAsync(denied);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.False(forbidden.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Empty(server.Api.Calls);
    }

    [Theory]
    [InlineData("GET", "/.well-known/oauth-authorization-server")]
    [InlineData("HEAD", "/.well-known/oauth-authorization-server")]
    [InlineData("GET", "/.well-known/openid-configuration")]
    [InlineData("HEAD", "/.well-known/openid-configuration")]
    [InlineData("GET", "/.well-known/oauth-authorization-server/mcp")]
    [InlineData("HEAD", "/.well-known/oauth-authorization-server/mcp")]
    [InlineData("GET", "/.well-known/openid-configuration/mcp")]
    [InlineData("HEAD", "/.well-known/openid-configuration/mcp")]
    [InlineData("GET", "/.well-known/unknown-discovery")]
    [InlineData("POST", "/.well-known/unknown-discovery")]
    [InlineData("GET", "/.well-known/oauth-protected-resource/unknown")]
    public async Task LocalAuthorizationServerDiscoveryIsAnonymousNotFound(string method, string path)
    {
        await using var server = await Server.Start(oauth: true);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await server.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(response.Headers.WwwAuthenticate);
        Assert.Empty(server.Api.Calls);
    }

    [Theory]
    [InlineData("GET", "/.well-known/oauth-protected-resource")]
    [InlineData("HEAD", "/.well-known/oauth-protected-resource")]
    [InlineData("GET", "/.well-known/oauth-protected-resource/mcp")]
    [InlineData("HEAD", "/.well-known/oauth-protected-resource/mcp")]
    public async Task SupportedResourceDiscoveryRemainsAnonymous(string method, string path)
    {
        await using var server = await Server.Start(oauth: true);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await server.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(response.Headers.WwwAuthenticate);
        Assert.Empty(server.Api.Calls);
    }

    [Fact]
    public async Task DiscoveryRequestLogsTimeAndClientWithoutUntrustedHeaderContents()
    {
        await using var server = await Server.Start(oauth: true);
        using var known = new HttpRequestMessage(HttpMethod.Get, "/.well-known/oauth-protected-resource/mcp");
        known.Headers.TryAddWithoutValidation("User-Agent", "undici/7.0 (secret-agent-comment)");
        known.Headers.TryAddWithoutValidation("X-Forwarded-For", "secret-forwarded-peer");
        using var knownResponse = await server.Http.SendAsync(known);
        Assert.Equal(HttpStatusCode.OK, knownResponse.StatusCode);
        using var unknown = new HttpRequestMessage(HttpMethod.Get, "/.well-known/secret-path-marker");
        unknown.Headers.TryAddWithoutValidation("User-Agent", "secret-agent-marker/secret-version-marker");
        using var unknownResponse = await server.Http.SendAsync(unknown);
        Assert.Equal(HttpStatusCode.NotFound, unknownResponse.StatusCode);
        var logs = string.Join('\n', server.Logs.Messages);
        Assert.Matches(@"timestamp=\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}\+00:00", logs);
        Assert.Contains("peer=127.0.0.1 userAgent=undici", logs);
        Assert.Contains("userAgent=<other>", logs);
        Assert.DoesNotContain("secret-", logs);
        Assert.Empty(server.Api.Calls);
    }

    [Fact]
    public async Task RejectedRequestsLogOriginAndStatusWithoutPayloadsOrCredentials()
    {
        await using var server = await Server.Start(oauth: true);
        using var rejected = server.Request("tools/call", new { name = "owl_agent_start", arguments = new { prompt = "secret-body-marker" } });
        rejected.RequestUri = new Uri("/mcp?token=secret-query-marker", UriKind.Relative);
        rejected.Headers.Add("Origin", "https://grok.com");
        using var response = await server.Http.SendAsync(rejected);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var invalid = new HttpRequestMessage(HttpMethod.Get, "/secret-path-marker?token=secret-query-marker");
        invalid.Headers.Add("Origin", "https://user:secret-origin-marker@attacker.example");
        using var invalidResponse = await server.Http.SendAsync(invalid);
        Assert.Equal(HttpStatusCode.Forbidden, invalidResponse.StatusCode);
        var logs = string.Join('\n', server.Logs.Messages);
        Assert.Contains("origin=https://grok.com status=403", logs);
        Assert.Contains("route=<other>", logs);
        Assert.Contains("origin=<invalid>", logs);
        Assert.DoesNotContain("secret-", logs);
        Assert.DoesNotContain(Server.Bearer, logs);
        Assert.Empty(server.Api.Calls);
    }

    [Theory]
    [InlineData("owl_audit_search")]
    [InlineData("owl_audit_session")]
    [InlineData("owl_mcp_profile_apply")]
    [InlineData("owl_agent_prompt_create")]
    [InlineData("owl_agent_prompt_update")]
    [InlineData("owl_agent_prompts")]
    [InlineData("owl_agent_session_configs")]
    [InlineData("owl_agent_model")]
    [InlineData("owl_agent_machines")]
    public async Task ForbiddenToolsCannotBeCalledByName(string name)
    {
        await using var server = await Server.Start();
        var result = await server.Tool(name, new { });
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Empty(server.Api.Calls);
    }

    [Theory]
    [InlineData("repo", "C:\\outside")]
    [InlineData("worktree", "C:\\outside")]
    [InlineData("sessionConfig", "sensitive-preset")]
    [InlineData("machineId", "other-machine")]
    [InlineData("workspaceId", "forbidden")]
    [InlineData("relativePath", "../outside")]
    [InlineData("relativePath", "..\\outside")]
    [InlineData("relativePath", "C:\\outside")]
    [InlineData("relativePath", "%2e%2e/outside")]
    [InlineData("relativePath", "folder:stream")]
    public async Task CloudStartRejectsUnsafeInputsBeforeCallingBackend(string key, string value)
    {
        await using var server = await Server.Start();
        var args = new Dictionary<string, object?> { ["agent"] = "solcodex", ["prompt"] = "do work", ["workspaceId"] = "w1", [key] = value };
        var result = await server.Tool("owl_agent_start", args);
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Empty(server.Api.Calls);
    }

    [Fact]
    public async Task PoolValidatesAllMembersBeforeLaunchingAndRejectsHiddenRawPaths()
    {
        await using var server = await Server.Start();
        var result = await server.Tool("owl_agent_pool_start", new { members = new object[]
        {
            new { memberId = "good", agent = "solcodex", prompt = "work", workspaceId = "w1" },
            new { memberId = "bad", agent = "solcodex", prompt = "work", workspaceId = "w1", repo = "C:\\outside" }
        } });
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Empty(server.Api.Calls);
    }

    [Fact]
    public async Task WorkspaceSubdirectoriesWorkAndReparsePointsCannotBeUsedAsDestinations()
    {
        await using var server = await Server.Start();
        var target = Path.Combine(server.Root, "child");
        var link = Path.Combine(server.Root, "linked");
        Directory.CreateDirectory(target);
        Assert.True(CloudApiClient.SafeDirectory(server.Root, target));
        Assert.False(CloudApiClient.SafeDirectory(server.Root, Path.GetDirectoryName(server.Root)!));
        var allowed = await server.Tool("owl_agent_start", new { agent = "solcodex", prompt = "work", workspaceId = "w1", relativePath = "child" });
        Assert.True(allowed.TryGetProperty("structuredContent", out _));
        Assert.Equal("child", Assert.Single(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start")).RelativePath);
        var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-EncodedCommand");
        // Single-quoted PowerShell literals escape apostrophes. Only this fresh fixture junction is created.
        var command = $"New-Item -ItemType Junction -Path '{link.Replace("'", "''")}' -Target '{target.Replace("'", "''")}' -ErrorAction Stop | Out-Null";
        info.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.False(CloudApiClient.SafeDirectory(server.Root, link));
        var denied = await server.Tool("owl_agent_start", new { agent = "solcodex", prompt = "work", workspaceId = "w1", relativePath = "linked" });
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Single(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
    }

    [Fact]
    public async Task DisallowedAgentsAndForeignIdempotentReplaysCannotLeakOrStopSessions()
    {
        await using var server = await Server.Start();
        var denied = await server.Tool("owl_agent_start", new { agent = "private-agent", prompt = "work", workspaceId = "w1" });
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Empty(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
        server.Sessions["foreign"] = server.Session("foreign") with { WorkspaceId = "w2", IdempotencyKey = "foreign-attempt", ExternalRefType = "task", ExternalRefId = "task-1" };
        var started = await server.Tool("owl_agent_start", new { agent = "solcodex", prompt = "work", workspaceId = "w1", idempotencyKey = "foreign-attempt", taskId = "task-1", onConflict = "replace" });
        Assert.DoesNotContain("foreign", started.GetProperty("structuredContent").GetProperty("session").GetProperty("internalSessionId").GetString());
        Assert.Empty(server.Api.BodiesOf<StopSessionRq>("api/v1/agents/sessions/stop"));
    }

    [Fact]
    public async Task FileChangesCannotExposeReportedPathsOutsideSessionRoot()
    {
        await using var server = await Server.Start();
        server.Api.Enqueue("api/v1/agents/sessions/file-changes", new GetSessionFileChangesRs([
            new SessionFileChangeData(1, "file.cs", Diff: "allowed diff"),
            new SessionFileChangeData(2, "../outside.cs", Diff: "private-marker"),
            new SessionFileChangeData(3, Path.Combine(Path.GetPathRoot(server.Root)!, "outside.cs"), Diff: "private-marker")]));
        var result = (await server.Tool("owl_agent_file_changes", new { internalSessionId = "s1" })).GetProperty("structuredContent");
        Assert.Equal(1, result.GetProperty("count").GetInt32());
        Assert.DoesNotContain("private-marker", result.GetRawText());
    }

    [Fact]
    public async Task PoolStartReturnsAllAuthorizedHandlesAndKeepsDerivedIdempotencyKeys()
    {
        await using var server = await Server.Start();
        var result = (await server.Tool("owl_agent_pool_start", new
        {
            poolId = "pool-1", members = new[] {
                new { memberId = "a", agent = "solcodex", prompt = "work a", workspaceId = "w1" },
                new { memberId = "b", agent = "solcodex", prompt = "work b", workspaceId = "w1" } }
        })).GetProperty("structuredContent");
        Assert.Equal(2, result.GetProperty("startedCount").GetInt32());
        Assert.Equal(2, result.GetProperty("runningCount").GetInt32());
        var requests = server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start");
        Assert.Equal(2, requests.Select(request => request.IdempotencyKey).Distinct().Count());
        Assert.All(requests, request => Assert.Equal("w1", request.WorkspaceId));
    }

    [Fact]
    public async Task ConcurrentWaitsAdmitOtherRequestsAndLeaveNoBackgroundWaits()
    {
        await using var server = await Server.Start();
        var waits = Enumerable.Range(0, 8).Select(_ => server.Tool("owl_agent_wait", new { internalSessionId = "s1" })).ToArray();
        var deadline = DateTime.UtcNow.AddMilliseconds(800);
        while (server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count < 8 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(8, server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count);
        using var overflow = server.Request("tools/list", new { });
        using var admitted = await server.Http.SendAsync(overflow);
        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        await Task.WhenAll(waits);
        var finalCount = server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count;
        await Task.Delay(100);
        Assert.Equal(finalCount, server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count);
    }

    [Fact]
    public async Task InactivityReturnsWithoutStoppingTheSessionAndHttpDisconnectDoesNotCancelWork()
    {
        await using var server = await Server.Start(waitSeconds: 3);
        var inactive = (await server.Tool("owl_agent_wait", new { internalSessionId = "s1", inactivitySeconds = 1 })).GetProperty("structuredContent");
        Assert.True(inactive.GetProperty("inactive").GetBoolean());
        Assert.False(inactive.GetProperty("timedOut").GetBoolean());
        Assert.Equal(AgentSessionStatus.Running, server.Sessions["s1"].Status);
        var before = server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count;
        using var request = server.Request("tools/call", new { name = "owl_agent_wait", arguments = new { internalSessionId = "s1", waitSeconds = 3 } });
        using var cancelled = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.Http.SendAsync(request, cancelled.Token));
        await Task.Delay(1300);
        Assert.True(server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count - before >= 2);
        // The transport disappeared, but the bounded observation still owns its work.
        // It finishes its requested 3-second observation normally; it never stops s1.
        await Task.Delay(2200);
        var finalCount = server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count;
        await Task.Delay(1100);
        Assert.Equal(finalCount, server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output").Count);
        Assert.Empty(server.Api.BodiesOf<StopSessionRq>("api/v1/agents/sessions/stop"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"method\":42}")]
    [InlineData("invalid json")]
    public async Task MalformedUnauthenticatedRequestsStillFailClosed(string body)
    {
        await using var server = await Server.Start(oauth: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        using var response = await server.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(server.Api.Calls);
    }

    [Theory]
    [InlineData("reasoning")]
    [InlineData("all")]
    [InlineData("tool")]
    public async Task PrivateStreamsCannotBeRequested(string stream)
    {
        await using var server = await Server.Start();
        var result = await server.Tool("owl_agent_output", new { internalSessionId = "s1", stream });
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Empty(server.Api.Calls);
    }

    [Fact]
    public async Task SessionsAndWorkspacesAreFilteredAndSensitiveFieldsAreRedacted()
    {
        await using var server = await Server.Start();
        server.Sessions["other-owner"] = server.Session("other-owner") with { OwnerUserId = "another-owner" };
        server.Sessions["other-workspace"] = server.Session("other-workspace") with { WorkspaceId = "w2" };
        server.Sessions["outside-path"] = server.Session("outside-path") with { Repo = Path.GetPathRoot(server.Root)! };
        server.Sessions["other-agent"] = server.Session("other-agent") with { LlmTypeID = 43 };
        var result = (await server.Tool("owl_agent_sessions", new { includeCompleted = true })).GetProperty("structuredContent");
        Assert.Equal(1, result.GetProperty("total").GetInt32());
        Assert.Equal("", result.GetProperty("sessions")[0].GetProperty("repo").GetString());
        Assert.DoesNotContain("private-marker", result.GetRawText());
        var workspaces = (await server.Tool("owl_agent_workspaces", new { })).GetProperty("structuredContent");
        Assert.Equal(1, workspaces.GetProperty("count").GetInt32());
        Assert.Equal("", workspaces.GetProperty("workspaces")[0].GetProperty("rootPath").GetString());
        server.Rows["s1"] = [server.Row("s1", 1, "reasoning", "private-marker"), server.Row("s1", 2, "agent", "visible response")];
        var output = await server.Tool("owl_agent_output", new { internalSessionId = "s1" });
        Assert.DoesNotContain("private-marker", output.GetRawText());
        Assert.Equal("visible response", output.GetProperty("structuredContent").GetProperty("messages")[0].GetProperty("text").GetString());
        Assert.EndsWith("Z", output.GetProperty("structuredContent").GetProperty("messages")[0].GetProperty("ts").GetString());
    }

    [Theory]
    [InlineData("owl_agent_send")]
    [InlineData("owl_agent_stop")]
    [InlineData("owl_agent_output")]
    [InlineData("owl_agent_wait")]
    [InlineData("owl_agent_usage")]
    [InlineData("owl_agent_file_changes")]
    public async Task ForeignSessionHandlesCannotReadOrMutate(string tool)
    {
        await using var server = await Server.Start();
        server.Sessions["foreign"] = server.Session("foreign") with { OwnerUserId = "different-owner" };
        var args = new Dictionary<string, object?> { ["internalSessionId"] = "foreign" };
        if (tool == "owl_agent_send") args["message"] = "turn";
        var result = await server.Tool(tool, args);
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.DoesNotContain(server.Api.Calls, c => c.Path.EndsWith("/send") || c.Path.EndsWith("/stop") || c.Path.Contains("/usage?") || c.Path.EndsWith("/file-changes"));
    }

    [Fact]
    public async Task StartsSendsStopsAndUsageUseOnlyAuthorizedBackendAndIdempotency()
    {
        await using var server = await Server.Start();
        var first = (await server.Tool("owl_agent_start", new { agent = "solcodex", prompt = "turn", workspaceId = "w1", thinking = "xhigh", idempotencyKey = "attempt-1", waitSeconds = 0 })).GetProperty("structuredContent");
        Assert.True(first.GetProperty("running").GetBoolean());
        var id = first.GetProperty("session").GetProperty("internalSessionId").GetString()!;
        var replay = (await server.Tool("owl_agent_start", new { agent = "solcodex", prompt = "turn", workspaceId = "w1", idempotencyKey = "attempt-1" })).GetProperty("structuredContent");
        Assert.Equal(id, replay.GetProperty("session").GetProperty("internalSessionId").GetString());
        var started = Assert.Single(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
        Assert.Equal("w1", started.WorkspaceId);
        Assert.Equal("", started.Repo);
        Assert.Null(started.Worktree);
        Assert.Equal("xhigh", started.Thinking);
        Assert.False((await server.Tool("owl_agent_send", new { internalSessionId = id, message = "next", waitSeconds = 0 })).TryGetProperty("isError", out _));
        var usage = await server.Tool("owl_agent_usage", new { internalSessionId = id });
        Assert.True(usage.TryGetProperty("structuredContent", out _));
        Assert.False((await server.Tool("owl_agent_stop", new { internalSessionId = id })).TryGetProperty("isError", out _));
        Assert.Equal(AgentSessionStatus.Stopped, server.Sessions[id].Status);
    }

    [Fact(Timeout = 10_000)]
    public async Task FullAccessHttpAdvertisesShortCloudWaitForBothWaitTools()
    {
        await using var server = await Server.Start(oauth: true, waitSeconds: 25, fullAccess: true);
        var tools = (await server.Rpc("tools/list", new { }, server.Token()))
            .GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();

        foreach (var name in new[] { "owl_agent_wait", "owl_agent_pool_wait_any" })
        {
            var tool = tools.Single(x => x.GetProperty("name").GetString() == name);
            var waitSeconds = tool.GetProperty("inputSchema").GetProperty("properties")
                .GetProperty("waitSeconds");
            Assert.Equal(25, waitSeconds.GetProperty("maximum").GetInt32());
            Assert.Equal(25, waitSeconds.GetProperty("default").GetInt32());
            var inactivitySeconds = tool.GetProperty("inputSchema").GetProperty("properties")
                .GetProperty("inactivitySeconds");
            Assert.Equal(25, inactivitySeconds.GetProperty("default").GetInt32());
        }
    }
    [Fact(Timeout = 65_000)]
    public async Task FullAccessHttpWaitWith25SecondLimitSurvivesOld20SecondLimit()
    {
        await using var server = await Server.Start(oauth: true, waitSeconds: 25, fullAccess: true);
        server.Http.Timeout = TimeSpan.FromSeconds(60);
        var tools = (await server.Rpc("tools/list", new { }, server.Token()))
            .GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        var waitTool = tools.Single(x => x.GetProperty("name").GetString() == "owl_agent_wait");
        var waitSchema = waitTool.GetProperty("inputSchema").GetProperty("properties")
            .GetProperty("waitSeconds");
        Assert.Equal(25, waitSchema.GetProperty("maximum").GetInt32());
        Assert.Equal(25, waitSchema.GetProperty("default").GetInt32());

        // The delay is over 20 seconds, using a fake backend only.
        // This catches a hidden HTTP 20/110-second deadline without starting agents.
        var completion = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(23));
            server.Rows["s1"] = [server.Row("s1", 1, "agent", "finished without restarting")];
            server.Sessions["s1"] = server.Sessions["s1"] with
            { Status = AgentSessionStatus.Completed };
        });
        var stopwatch = Stopwatch.StartNew();
        var result = (await server.Tool("owl_agent_wait", new
        {
            internalSessionId = "s1", afterSeq = 0, waitSeconds = 25,
            requireProgress = true, inactivitySeconds = 0
        }, server.Token())).GetProperty("structuredContent");
        stopwatch.Stop();
        await completion;
        Assert.True(stopwatch.Elapsed > TimeSpan.FromSeconds(20));
        Assert.False(result.GetProperty("timedOut").GetBoolean());
        Assert.Equal("finished without restarting",
            result.GetProperty("messages")[0].GetProperty("text").GetString());
        Assert.Equal(1, result.GetProperty("lastSeq").GetInt64());
        Assert.Empty(server.Api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
    }
    [Fact]
    public async Task ShortWaitIgnoresPreviousIdleAndUserOnlyOutputThenRecoversFromCursor()
    {
        await using var server = await Server.Start();
        server.Sessions["s1"] = server.Session("s1") with { Status = AgentSessionStatus.Idle };
        server.Rows["s1"] = [server.Row("s1", 11, "user", "requested turn")];
        var timedOut = (await server.Tool("owl_agent_wait", new { internalSessionId = "s1", afterSeq = 10, waitSeconds = 7200 })).GetProperty("structuredContent");
        Assert.True(timedOut.GetProperty("timedOut").GetBoolean());
        Assert.Equal(11, timedOut.GetProperty("lastSeq").GetInt64());
        Assert.True(timedOut.GetProperty("resumeRequireProgress").GetBoolean());
        Assert.InRange(server.Api.Calls.Count(c => c.Path.EndsWith("/output")), 2, 3);
        server.Rows["s1"] = [server.Row("s1", 11, "user", "requested turn"), server.Row("s1", 12, "agent", "done")];
        var resumed = (await server.Tool("owl_agent_wait", new { internalSessionId = "s1", afterSeq = 11, requireProgress = true })).GetProperty("structuredContent");
        Assert.False(resumed.GetProperty("timedOut").GetBoolean());
        Assert.Equal(12, resumed.GetProperty("lastSeq").GetInt64());
        Assert.Equal("done", resumed.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task PartialProgressSurvivesStatelessContinuationWithoutWaitingForDuplicateOutput()
    {
        await using var server = await Server.Start();
        server.Rows["s1"] = [server.Row("s1", 1, "reasoning", "private-marker")];
        var timedOut = (await server.Tool("owl_agent_wait", new { internalSessionId = "s1", waitSeconds = 7200 })).GetProperty("structuredContent");
        Assert.True(timedOut.GetProperty("timedOut").GetBoolean());
        Assert.False(timedOut.GetProperty("resumeRequireProgress").GetBoolean());
        Assert.DoesNotContain("private-marker", timedOut.GetRawText());
        server.Sessions["s1"] = server.Sessions["s1"] with { Status = AgentSessionStatus.Completed };
        var resumed = (await server.Tool("owl_agent_wait", new { internalSessionId = "s1", afterSeq = 1, requireProgress = false })).GetProperty("structuredContent");
        Assert.False(resumed.GetProperty("timedOut").GetBoolean());
        Assert.Equal(1, resumed.GetProperty("lastSeq").GetInt64());
    }

    [Theory]
    [InlineData(AgentSessionStatus.Failed)]
    [InlineData(AgentSessionStatus.Stopped)]
    public async Task FailedAndStoppedReturnImmediatelyWithoutProgress(AgentSessionStatus status)
    {
        await using var server = await Server.Start();
        server.Sessions["s1"] = server.Session("s1") with { Status = status };
        var result = (await server.Tool("owl_agent_wait", new { internalSessionId = "s1" })).GetProperty("structuredContent");
        Assert.False(result.GetProperty("timedOut").GetBoolean());
        Assert.Single(server.Api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output"));
    }

    [Fact]
    public async Task PoolTimeoutKeepsOriginalCursorsAndResumesWithFirstReadyMember()
    {
        await using var server = await Server.Start();
        server.Sessions["s2"] = server.Session("s2");
        var pending = new[] { new AgentPoolCursor("a", "s1", 5), new AgentPoolCursor("b", "s2", 9) };
        var timedOut = (await server.Tool("owl_agent_pool_wait_any", new { poolId = "p", pending, waitSeconds = 7200 })).GetProperty("structuredContent");
        Assert.True(timedOut.GetProperty("timedOut").GetBoolean());
        Assert.Empty(timedOut.GetProperty("ready").EnumerateArray());
        Assert.Equal(pending, JsonSerializer.Deserialize<AgentPoolCursor[]>(timedOut.GetProperty("pending"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        server.Sessions["s1"] = server.Sessions["s1"] with { Status = AgentSessionStatus.Idle };
        server.Rows["s1"] = [server.Row("s1", 6, "agent", "done")];
        var resumed = (await server.Tool("owl_agent_pool_wait_any", new { poolId = "p", pending = timedOut.GetProperty("pending") })).GetProperty("structuredContent");
        Assert.Equal("a", resumed.GetProperty("ready")[0].GetProperty("memberId").GetString());
        Assert.Equal(9, resumed.GetProperty("pending")[0].GetProperty("afterSeq").GetInt64());
        Assert.Single(resumed.GetProperty("pending").EnumerateArray());
    }

    [Fact]
    public async Task RequestSizeIsBoundedWithoutAnAdmissionRateLimit()
    {
        await using var server = await Server.Start();
        using var large = server.Request("tools/list", new { padding = new string('a', CloudHttpServer.MaximumBodyBytes) });
        using var denied = await server.Http.SendAsync(large);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, denied.StatusCode);
        for (var i = 0; i < 121; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/unused");
            request.Headers.Authorization = new("Bearer", Server.Bearer);
            using var response = await server.Http.SendAsync(request);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
        Assert.Empty(server.Api.Calls);
    }

    [Fact(Timeout = 30_000)]
    public async Task ConcurrentWaitCallsAreNotRejectedByAHostConcurrencyCap()
    {
        await using var server = await Server.Start(waitSeconds: 1);
        var calls = Enumerable.Range(0, 12).Select(_ => server.Tool("owl_agent_wait",
            new { internalSessionId = "s1", waitSeconds = 1 })).ToArray();
        var results = await Task.WhenAll(calls);
        Assert.Equal(12, results.Length);
        Assert.All(results, result => Assert.True(result.GetProperty("structuredContent").GetProperty("timedOut").GetBoolean()));
        Assert.Empty(server.Api.BodiesOf<StopSessionRq>("api/v1/agents/sessions/stop"));
    }

    [Fact]
    public async Task OAuthPublishesDiscoveryChallengesAndPerToolSecuritySchemes()
    {
        await using var server = await Server.Start(oauth: true);
        using var metadata = await server.Http.GetAsync("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        var document = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync());
        Assert.Equal("https://mcp.example/mcp", document.RootElement.GetProperty("resource").GetString());
        Assert.Equal("https://issuer.example/", document.RootElement.GetProperty("authorization_servers")[0].GetString());
        using var noToken = server.Request("tools/call", new { name = "owl_agent_list", arguments = new { } }, token: "invalid");
        using var denied = await server.Http.SendAsync(noToken);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Contains("resource_metadata=\"https://mcp.example/.well-known/oauth-protected-resource/mcp\"", denied.Headers.WwwAuthenticate.ToString());
        var authError = JsonDocument.Parse(await denied.Content.ReadAsStringAsync()).RootElement.GetProperty("result");
        Assert.True(authError.GetProperty("isError").GetBoolean());
        Assert.Contains("error_description=", authError.GetProperty("_meta").GetProperty("mcp/www_authenticate")[0].GetString());
        var token = server.Token();
        var initialized = await server.Rpc("initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "oauth-test", version = "1" } }, token);
        Assert.True(initialized.TryGetProperty("result", out _));
        var tools = (await server.Rpc("tools/list", new { }, token)).GetProperty("result").GetProperty("tools");
        foreach (var tool in tools.EnumerateArray())
        {
            Assert.Equal("oauth2", tool.GetProperty("securitySchemes")[0].GetProperty("type").GetString());
            Assert.Equal("owlagents", tool.GetProperty("securitySchemes")[0].GetProperty("scopes")[0].GetString());
            Assert.True(tool.GetProperty("_meta").TryGetProperty("securitySchemes", out _));
        }
        Assert.True((await server.Tool("owl_agent_list", new { includePrompts = false }, token)).TryGetProperty("structuredContent", out _));
        // Optional generic-client credential shares the endpoint and the same dedicated owner.
        Assert.True((await server.Tool("owl_agent_list", new { includePrompts = false })).TryGetProperty("structuredContent", out _));
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("scope")]
    [InlineData("subject")]
    [InlineData("signature")]
    [InlineData("algorithm")]
    [InlineData("no-exp")]
    [InlineData("audience-slash")]
    [InlineData("multiple-subjects")]
    public async Task OAuthRejectsUntrustedTokensBeforeAnyBackendCall(string defect)
    {
        await using var server = await Server.Start(oauth: true);
        using var request = server.Request("tools/call", new { name = "owl_agent_list", arguments = new { } }, server.Token(defect));
        using var response = await server.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("resource_metadata", response.Headers.WwwAuthenticate.ToString());
        Assert.Empty(server.Api.Calls);
    }

    internal sealed class HttpLogs : ILoggerProvider
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, Messages);
        public void Dispose() { }

        private sealed class Capture(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => category == CloudHttpServer.HttpLogCategory;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) messages.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class Server : IAsyncDisposable
    {
        internal const string Bearer = "cloud-test-bearer-secret-0000000000";
        internal string Root { get; } = Path.Combine(AppContext.BaseDirectory, "cloud-tests-" + Guid.NewGuid().ToString("N"));
        internal FakeOwlApiClient Api { get; } = new();
        internal ConcurrentDictionary<string, AgentSessionData> Sessions { get; } = new(StringComparer.Ordinal);
        internal ConcurrentDictionary<string, SessionOutputData[]> Rows { get; } = new(StringComparer.Ordinal);
        internal WebApplication App { get; private set; } = null!;
        internal HttpClient Http { get; private set; } = null!;
        internal HttpLogs Logs { get; } = new();
        private readonly RSA rsa = RSA.Create(2048);
        private readonly RsaSecurityKey key;
        private int nextId;

        private Server()
        {
            Directory.CreateDirectory(Root);
            key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
            Sessions["s1"] = Session("s1");
            Api.Enqueue("api/v1/agents/workspaces", new GetAgentWorkspacesRs([
                new AgentWorkspaceData("w1", "allowed", Root), new AgentWorkspaceData("w2", "forbidden", Root)]));
            Api.Enqueue("api/agents/configs/search", new GetAgentConfigsRs([
                new AgentConfigData(7, 42, "model", "solcodex", DefaultThinking: "xhigh", ProviderKey: "codex", ModelId: "model", ThinkingOptions: "high,xhigh"),
                new AgentConfigData(8, 43, "other", "private-agent", ProviderKey: "codex", ModelId: "other")]));
            Api.Enqueue("api/v1/agents/providers", new GetAgentProvidersRs([new AgentProviderTypeData(1, "Codex", "codex")]));
            Api.Enqueue("api/v1/agents/providers/capabilities", new GetAgentProviderCapabilitiesRs([new AgentProviderCapabilitiesData("codex")]));
            Api.Enqueue("api/v1/agents/llmtypes", new GetLlmTypesRs([
                new LlmTypeData(42, 1, "model", "codex", "model", "high,xhigh"), new LlmTypeData(43, 1, "other", "codex", "other")]));
            Api.Enqueue("api/v1/agents/machines", new GetMachinesRs([new MachineData("machine", "cloud-owner")]));
            Api.Respond<GetSessionsRq>("api/v1/agents/sessions/search", _ => new GetSessionsRs(Sessions.Values.ToArray()));
            Api.Respond<GetSessionOutputRq>("api/v1/agents/sessions/output", request =>
            {
                Sessions.TryGetValue(request.InternalSessionId, out var session);
                var rows = Rows.GetValueOrDefault(request.InternalSessionId, []);
                return new GetSessionOutputRs(rows.Where(row => row.Seq > request.AfterSeq).Take(request.MaxLines).ToArray(), rows.LastOrDefault()?.Seq ?? session?.LastSeq ?? 0, null, session);
            });
            Api.Respond<StartSessionRq>("api/v1/agents/sessions/start", request =>
            {
                var id = "started-" + Interlocked.Increment(ref nextId);
                var session = Session(id) with { IdempotencyKey = request.IdempotencyKey!, Thinking = request.Thinking, Prompt = request.Prompt, WorkspaceId = request.WorkspaceId };
                Sessions[id] = session;
                return new StartSessionRs(session);
            });
            Api.Respond<SendSessionMessageRq>("api/v1/agents/sessions/send", _ => null);
            Api.Respond<StopSessionRq>("api/v1/agents/sessions/stop", request =>
            {
                Sessions[request.InternalSessionId] = Sessions[request.InternalSessionId] with { Status = AgentSessionStatus.Stopped };
                return null;
            });
            Api.Enqueue("api/v1/agents/sessions/started-1/usage", new GetSessionUsageRs(null, [], 0));
        }

        internal AgentSessionData Session(string id) => new(InternalSessionId: id, OwnerUserId: "cloud-owner", Provider: "codex",
            Repo: Root, WorkspaceId: "w1", LlmTypeID: 42, Status: AgentSessionStatus.Running,
            Prompt: "private-marker", Metadata: "private-marker", StatusReason: "private-marker", ExternalSessionId: "private-marker", CreatedAt: DateTime.UtcNow);
        internal SessionOutputData Row(string id, long seq, string stream, string text) => new(id, seq, stream, text,
            new DateTime(2026, 10, 10, 10, 0, 0, DateTimeKind.Unspecified), MessageId: "m" + seq, Phase: "final");

        internal static async Task<Server> Start(bool oauth = false, int waitSeconds = 1, bool fullAccess = false, string? remoteOrigin = null)
        {
            var server = new Server();
            var cloud = new CloudOptions
            {
                Port = 0, WaitSeconds = waitSeconds, BackendOwner = "cloud-owner", FullAccess = fullAccess, WorkspaceIds = new HashSet<string> { "w1" }, AgentIds = new HashSet<int> { 7 },
                BearerHash = SHA256.HashData(Encoding.UTF8.GetBytes(Bearer)), Hosts = new HashSet<string> { "localhost", "127.0.0.1", "mcp.example" },
                Origins = new HashSet<string>(new[] { "http://localhost:5082", "http://127.0.0.1:5082", remoteOrigin }.OfType<string>()), AuthMode = oauth ? "oauth" : "bearer",
                Authority = "https://issuer.example/", Resource = "https://mcp.example/mcp", Subject = "cloud-sub"
            };
            var backend = OwlOptions.FromEnvironment() with { ApiKey = "backend-test-key-distinct-00000000", AgentPollInterval = TimeSpan.FromMilliseconds(1) };
            server.App = CloudHttpServer.Build(cloud, backend, server.Api, services =>
            {
                services.AddLogging(logging => logging.AddProvider(server.Logs));
                if (!oauth) return;
                services.PostConfigure<JwtBearerOptions>("owl-oauth", options =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = cloud.Authority };
                    configuration.SigningKeys.Add(server.key);
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            });
            try
            {
                await server.App.StartAsync();
                var address = server.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                server.Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
                return server;
            }
            catch { await server.DisposeAsync(); throw; }
        }

        internal string Token(string? defect = null)
        {
            var claims = new Dictionary<string, object> { ["sub"] = defect == "subject" ? "wrong-sub" : "cloud-sub", ["scope"] = defect == "scope" ? "other" : "owlagents" };
            if (defect == "multiple-subjects") claims["sub"] = new[] { "cloud-sub", "wrong-sub" };
            var signing = defect switch
            {
                "signature" => new SigningCredentials(new RsaSecurityKey(RSA.Create(2048)) { KeyId = "wrong-key" }, SecurityAlgorithms.RsaSha256),
                "algorithm" => new SigningCredentials(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)), SecurityAlgorithms.HmacSha256),
                _ => new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
            };
            return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
            {
                Claims = claims, Issuer = defect == "issuer" ? "https://wrong.example/" : "https://issuer.example/",
                Audience = defect == "audience" ? "https://wrong.example/mcp" : defect == "audience-slash" ? "https://mcp.example/mcp/" : "https://mcp.example/mcp",
                NotBefore = DateTime.UtcNow.AddMinutes(defect == "future" ? 10 : -10),
                Expires = defect == "no-exp" ? null : DateTime.UtcNow.AddMinutes(defect == "expired" ? -5 : 5), SigningCredentials = signing
            });
        }

        internal HttpRequestMessage Request(string method, object parameters, string? token = null, string protocol = "2025-11-25")
        {
            var rpcParams = JsonSerializer.SerializeToNode(parameters, OwlAgents.Mcp.Program.ToolJsonOptions)!;
            if (protocol == "2026-07-28") rpcParams["_meta"] = new System.Text.Json.Nodes.JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = protocol,
                ["io.modelcontextprotocol/clientCapabilities"] = new System.Text.Json.Nodes.JsonObject(),
                ["io.modelcontextprotocol/clientInfo"] = new System.Text.Json.Nodes.JsonObject { ["name"] = "local-test", ["version"] = "1" }
            };
            var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = rpcParams }, OwlAgents.Mcp.Program.ToolJsonOptions), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? Bearer);
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", protocol);
            if (protocol == "2026-07-28")
            {
                request.Headers.Add("MCP-Method", method);
                if (method == "tools/call") request.Headers.Add("MCP-Name", rpcParams["name"]!.GetValue<string>());
            }
            return request;
        }
        internal async Task<JsonElement> Rpc(string method, object parameters, string? token = null, string protocol = "2025-11-25")
        {
            using var request = Request(method, parameters, token, protocol);
            using var response = await Http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"HTTP {response.StatusCode}: {body}");
            Assert.False(response.Headers.Contains("Mcp-Session-Id"));
            var json = body.TrimStart().StartsWith('{') ? body : body.Split('\n').Last(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        internal async Task<JsonElement> Tool(string name, object arguments, string? token = null, string protocol = "2025-11-25") =>
            (await Rpc("tools/call", new { name, arguments }, token, protocol)).GetProperty("result");

        public async ValueTask DisposeAsync()
        {
            Http?.Dispose();
            if (App is not null) { await App.StopAsync(); await App.DisposeAsync(); }
            rsa.Dispose();
            // Only the fixture directory created in the test output workspace can be removed.
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(Root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Directory.Exists(Root))
            {
                // Unlink fixture reparse points before recursive cleanup; never traverse them.
                foreach (var child in Directory.EnumerateDirectories(Root))
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) Directory.Delete(child, recursive: false);
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
