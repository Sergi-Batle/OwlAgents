using System.Diagnostics;
using OwlAgents.Core.Configuration;
using OwlAgents.Mcp.Cloud;

namespace OwlAgents.Tests;

public sealed class CloudOptionsTests
{
    private const string BackendKey = "backend-test-key-distinct-00000000";
    private const string CloudKey = "cloud-test-key-distinct-0000000000";
    private static Dictionary<string, string?> Valid() => new()
    {
        ["OWLAGENTS_MCP_BEARER_TOKEN"] = CloudKey,
        ["OWLAGENTS_MCP_BACKEND_OWNER"] = "dedicated-owner",
        ["OWLAGENTS_MCP_ALLOWED_WORKSPACE_IDS"] = "w1,w2",
        ["OWLAGENTS_MCP_ALLOWED_AGENT_IDS"] = "7,9"
    };
    private static CloudOptions Parse(Dictionary<string, string?> values, string? key = BackendKey) =>
        CloudOptions.FromEnvironment(OwlOptions.FromEnvironment() with { ApiKey = key }, name => values.GetValueOrDefault(name));

    [Fact]
    public void StdioIsDefaultAndCloudSettingsHaveNoEffectOnTransportSelection()
    {
        Assert.Equal("stdio", CloudOptions.Transport(null));
        Assert.Equal("stdio", CloudOptions.Transport(""));
        Assert.Equal("stdio", CloudOptions.Transport("stdio"));
        Assert.Equal("http", CloudOptions.Transport(" HTTP "));
        Assert.Throws<InvalidOperationException>(() => CloudOptions.Transport("sse"));
        var options = Parse(Valid());
        Assert.Equal(5082, options.Port);
        Assert.Equal(20, options.WaitSeconds);
        Assert.Contains("http://localhost:5082", options.Origins);
        Assert.Contains("127.0.0.1", options.Hosts);
        Assert.True(options.MatchesBearer("Bearer " + CloudKey));
        Assert.False(options.MatchesBearer("Bearer " + BackendKey));
        Assert.False(options.MatchesBearer("Bearer " + CloudKey + " "));
        Assert.DoesNotContain(CloudKey, options.ToString());
    }

    [Theory]
    [InlineData(45)]
    [InlineData(300)]
    [InlineData(1800)]
    [InlineData(7200)]
    public void CloudWaitBudgetCapsLegacyLargeOverridesAt25Seconds(int seconds)
    {
        var values = Valid();
        values["OWLAGENTS_MCP_MAX_WAIT_SECONDS"] = seconds.ToString();
        Assert.Equal(Math.Min(seconds, 25), Parse(values).WaitSeconds);
    }
    [Theory]
    [InlineData("BEARER_TOKEN")]
    [InlineData("BACKEND_OWNER")]
    [InlineData("ALLOWED_WORKSPACE_IDS")]
    [InlineData("ALLOWED_AGENT_IDS")]
    public void HttpFailsClosedWithoutEachRequiredSetting(string setting)
    {
        var values = Valid();
        values.Remove("OWLAGENTS_MCP_" + setting);
        Assert.Throws<InvalidOperationException>(() => Parse(values));
    }

    [Theory]
    [InlineData("BEARER_TOKEN", "short")]
    [InlineData("BEARER_TOKEN", BackendKey)]
    [InlineData("ALLOWED_WORKSPACE_IDS", "*")]
    [InlineData("ALLOWED_WORKSPACE_IDS", "w1,")]
    [InlineData("ALLOWED_AGENT_IDS", "0")]
    [InlineData("ALLOWED_AGENT_IDS", "7,")]
    [InlineData("ALLOWED_ORIGINS", "https://trusted.example/")]
    [InlineData("ALLOWED_ORIGINS", "https://trusted.example/path")]
    [InlineData("ALLOWED_ORIGINS", "https://*.example")]
    [InlineData("ALLOWED_HOSTS", "*.example")]
    [InlineData("ALLOWED_HOSTS", "trusted.example:443")]
    [InlineData("MAX_WAIT_SECONDS", "7201")]
    [InlineData("MAX_WAIT_SECONDS", "0")]
    [InlineData("HTTP_PORT", "0")]
    [InlineData("AUTH_MODE", "none")]
    [InlineData("BACKEND_OWNER", "owl")]
    public void UnsafeConfigurationIsRejectedWithoutEchoingSecrets(string setting, string value)
    {
        var values = Valid();
        values["OWLAGENTS_MCP_" + setting] = value;
        var error = Assert.Throws<InvalidOperationException>(() => Parse(values));
        Assert.DoesNotContain(BackendKey, error.Message);
        Assert.DoesNotContain(CloudKey, error.Message);
    }

    [Fact]
    public void HttpRequiresBackendCredentialAndOAuthRequiresExplicitExternalProviderAndSubject()
    {
        Assert.Throws<InvalidOperationException>(() => Parse(Valid(), null));
        var values = Valid();
        values["OWLAGENTS_MCP_AUTH_MODE"] = "oauth";
        Assert.Throws<InvalidOperationException>(() => Parse(values));
        values["OWLAGENTS_MCP_OAUTH_AUTHORITY"] = "https://issuer.example/";
        values["OWLAGENTS_MCP_OAUTH_RESOURCE"] = "https://mcp.example/mcp";
        Assert.Throws<InvalidOperationException>(() => Parse(values));
        values["OWLAGENTS_MCP_OAUTH_SUBJECT"] = "subject-1";
        values.Remove("OWLAGENTS_MCP_BEARER_TOKEN");
        var options = Parse(values);
        Assert.Null(options.BearerHash);
        Assert.Contains("mcp.example", options.Hosts);
        Assert.Equal("https://mcp.example/.well-known/oauth-protected-resource/mcp", options.MetadataUrl);
        values["OWLAGENTS_MCP_OAUTH_AUTHORITY"] = "http://issuer.example";
        Assert.Throws<InvalidOperationException>(() => Parse(values));
        values["OWLAGENTS_MCP_OAUTH_AUTHORITY"] = "https://issuer.example/";
        values["OWLAGENTS_MCP_OAUTH_RESOURCE"] = "https://mcp.example/other";
        Assert.Throws<InvalidOperationException>(() => Parse(values));
    }

    [Fact]
    public void FullAccessUsesHistoricalOwnerAndNoWorkspaceOrAgentAllowlistButRequiresOAuth()
    {
        var values = new Dictionary<string, string?>
        {
            ["OWLAGENTS_MCP_FULL_ACCESS"] = "true",
            ["OWLAGENTS_MCP_BACKEND_OWNER"] = "owl",
            ["OWLAGENTS_MCP_AUTH_MODE"] = "oauth",
            ["OWLAGENTS_MCP_OAUTH_AUTHORITY"] = "https://issuer.example/",
            ["OWLAGENTS_MCP_OAUTH_RESOURCE"] = "https://mcp.example/mcp",
            ["OWLAGENTS_MCP_OAUTH_SUBJECT"] = "only-this-user"
        };
        var settings = Parse(values);
        Assert.True(settings.FullAccess);
        Assert.Equal("owl", settings.BackendOwner);
        Assert.Empty(settings.AgentIds);
        Assert.Empty(settings.WorkspaceIds);

        values["OWLAGENTS_MCP_AUTH_MODE"] = "bearer";
        values["OWLAGENTS_MCP_BEARER_TOKEN"] = CloudKey;
        Assert.Throws<InvalidOperationException>(() => Parse(values));
        values["OWLAGENTS_MCP_AUTH_MODE"] = "oauth";
        values.Remove("OWLAGENTS_MCP_BEARER_TOKEN");
        var backend = OwlOptions.FromEnvironment() with { ApiKey = BackendKey, ApiBaseUrl = new Uri("http://192.0.2.7:5081") };
        Assert.Throws<InvalidOperationException>(() =>
            CloudOptions.FromEnvironment(backend, name => values.GetValueOrDefault(name)));
    }
    [Fact(Timeout = 30_000)]
    public async Task ExecutableRefusesHttpStartupWithoutCloudToken()
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(typeof(OwlAgents.Mcp.Program).Assembly.Location);
        info.Environment["OWLAGENTS_MCP_TRANSPORT"] = "http";
        info.Environment["OWLAGENTS_MCP_AUTH_MODE"] = "bearer";
        info.Environment["OWLAGENTS_API_KEY"] = BackendKey;
        info.Environment.Remove("OWLAGENTS_MCP_BEARER_TOKEN");
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.NotEqual(0, process.ExitCode);
        Assert.Empty(await stdout);
        Assert.Contains("OWLAGENTS_MCP_BEARER_TOKEN is required", await stderr);
        Assert.DoesNotContain(BackendKey, await stderr);
    }
}
