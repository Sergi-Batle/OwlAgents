using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static OwlAgents.VisualApi.Tests.VisualEndpointTests;

namespace OwlAgents.VisualApi.Tests;

// All HTTP goes through the existing in-process TestServer. No production host or sockets.
public sealed class VisualWorkspaceWave3Tests
{
    [Fact]
    public async Task Explicit_selection_partitions_all_collections_for_two_granted_projects_and_owners()
    {
        await using var fixture = await Fixture.StartAsync("true");
        Grant(fixture, "project-B", "alice");
        var a = fixture.Create("alice");
        var b = fixture.Create("alice", "project-B");
        fixture.Create("bob", "project-B");
        fixture.Create("alice", "denied-C");
        foreach (var (workspace, expected) in new[] { ("synthetic", a), ("project-B", b) })
        {
            using var json = await fixture.JsonAsync("sessions?workspaceId=" + workspace, "alice");
            var root = json.RootElement;
            Assert.True(root.GetProperty("enabled").GetBoolean());
            Assert.Equal("alice", root.GetProperty("ownerUserId").GetString());
            Assert.Equal(workspace, root.GetProperty("workspaceId").GetString());
            foreach (var array in new[] { "workers", "runs", "windows", "tabs" })
                Assert.Single(root.GetProperty(array).EnumerateArray());
            Assert.Equal(expected.WorkerId, root.GetProperty("workers")[0].GetProperty("workerId").GetGuid());
            Assert.Equal(expected.RunId, root.GetProperty("runs")[0].GetProperty("runId").GetGuid());
            Assert.Equal(workspace, root.GetProperty("runs")[0].GetProperty("workspaceId").GetString());
            Assert.Equal(expected.WindowId, root.GetProperty("windows")[0].GetProperty("windowId").GetGuid());
            Assert.Equal(expected.RunId, root.GetProperty("tabs")[0].GetProperty("runId").GetGuid());
            Assert.False(root.GetProperty("tabs")[0].GetProperty("capture").GetProperty("allowed").GetBoolean());
            using var health = await fixture.JsonAsync("health?workspaceId=" + workspace, "alice");
            Assert.Equal(1, health.RootElement.GetProperty("workers").GetInt32());
            Assert.False(health.RootElement.GetProperty("framesEnabled").GetBoolean());
        }
        // Grants are exact-owner, not just a workspace existence check.
        using var deniedBob = await fixture.JsonAsync("sessions?workspaceId=project-B", "bob");
        AssertDisabled(deniedBob.RootElement);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../invalid")]
    public async Task Explicit_granted_project_does_not_require_a_global_default(string? defaultWorkspace)
    {
        await using var fixture = await Fixture.StartAsync("true", workspace: defaultWorkspace);
        fixture.Create("alice");
        using var selected = await fixture.JsonAsync("sessions?workspaceId=synthetic", "alice");
        Assert.True(selected.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Single(selected.RootElement.GetProperty("runs").EnumerateArray());
        using var noSelector = await fixture.JsonAsync("sessions", "alice");
        AssertDisabled(noSelector.RootElement);
    }

    [Theory]
    [InlineData("denied-C")]
    [InlineData("missing")]
    [InlineData("")]
    [InlineData("%20synthetic")]
    [InlineData("synthetic%20")]
    [InlineData("../synthetic")]
    [InlineData("synthetic%3AOwners")]
    [InlineData("https%3A%2F%2Fexample.invalid")]
    [InlineData("%252Fsynthetic")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("synthetic&workspaceId=synthetic")]
    [InlineData("synthetic&workspaceId=denied-C")]
    [InlineData("synthetic&WORKSPACEID=synthetic")]
    public async Task Invalid_or_ungranted_selector_never_falls_back_and_does_not_subscribe(string selector)
    {
        await using var fixture = await Fixture.StartAsync("true", maxSubscriptions: 1);
        fixture.Create("alice");
        fixture.Create("alice", "denied-C");
        using var snapshot = await fixture.JsonAsync("sessions?workspaceId=" + selector, "alice");
        AssertDisabled(snapshot.RootElement);
        using var health = await fixture.JsonAsync("health?workspaceId=" + selector, "alice");
        Assert.False(health.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, health.RootElement.GetProperty("workers").GetInt32());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = Fixture.Request("events?workspaceId=" + selector, "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("ready", ready.Name);
        Assert.False(ready.Data.GetProperty("enabled").GetBoolean());
        Assert.Equal("", ready.Data.GetProperty("workspaceId").GetString());
        Assert.Equal(0, ready.Data.GetProperty("version").GetInt64());
        using var slot = fixture.Manager.SubscribeScoped("alice", "synthetic");
    }

    [Theory]
    [InlineData("SYNTHETIC", "alice")]
    [InlineData("synthetic", "ALICE")]
    public async Task Config_case_folding_does_not_grant_another_exact_core_identity(string workspace, string owner)
    {
        await using var fixture = await Fixture.StartAsync("true");
        fixture.Create(owner, workspace);
        using var json = await fixture.JsonAsync("sessions?workspaceId=" + workspace, owner);
        AssertDisabled(json.RootElement);
    }

    [Fact]
    public async Task Workspace_choice_never_selects_owner_from_query_headers_or_body()
    {
        await using var fixture = await Fixture.StartAsync("true");
        Grant(fixture, "project-B", "bob");
        fixture.Create("bob", "project-B");
        fixture.Create("alice");
        using var request = Fixture.Request("sessions?workspaceId=project-B&ownerUserId=bob&owner=bob", "alice");
        request.Headers.Add("X-Owner-User-Id", "bob");
        request.Headers.Add("X-Workspace-Id", "synthetic");
        request.Content = new StringContent("{\"ownerUserId\":\"bob\",\"workspaceId\":\"synthetic\"}");
        using var response = await fixture.Client.SendAsync(request);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("alice", json.RootElement.GetProperty("ownerUserId").GetString());
        AssertDisabled(json.RootElement);
    }

    [Fact]
    public async Task Wildcard_nested_or_empty_grants_are_not_exact_owner_grants()
    {
        await using var fixture = await Fixture.StartAsync("true");
        var config = fixture.App.Services.GetRequiredService<IConfiguration>();
        Grant(fixture, "project-B", "*");
        config["Visual:Workspaces:project-B:Owners:1:Owner"] = "alice";
        config["Visual:Workspaces:project-B:Owners:2"] = "";
        fixture.Create("alice", "project-B");
        using var json = await fixture.JsonAsync("sessions?workspaceId=project-B", "alice");
        AssertDisabled(json.RootElement);
    }

    [Fact]
    public async Task Body_and_header_are_not_workspace_selectors_and_missing_manager_stays_disabled()
    {
        await using var fixture = await Fixture.StartAsync("true", registerManager: false);
        Grant(fixture, "project-B", "alice");
        using var request = Fixture.Request("sessions", "alice");
        request.Headers.Add("X-Workspace-Id", "project-B");
        request.Content = new StringContent("{\"workspaceId\":\"project-B\"}");
        using var response = await fixture.Client.SendAsync(request);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("synthetic", json.RootElement.GetProperty("workspaceId").GetString());
        using var selected = await fixture.JsonAsync("sessions?workspaceId=project-B", "alice");
        Assert.False(selected.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("project-B", selected.RootElement.GetProperty("workspaceId").GetString());
        Assert.Empty(selected.RootElement.GetProperty("tabs").EnumerateArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("invalid")]
    public async Task Explicit_valid_selection_does_not_enable_feature(string? enabled)
    {
        await using var fixture = await Fixture.StartAsync(enabled, maxSubscriptions: 1);
        fixture.Create("alice");
        using var json = await fixture.JsonAsync("sessions?workspaceId=synthetic", "alice");
        Assert.False(json.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Empty(json.RootElement.GetProperty("tabs").EnumerateArray());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = Fixture.Request("events?workspaceId=synthetic", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        Assert.False(ready.Data.GetProperty("enabled").GetBoolean());
        Assert.Equal("synthetic", ready.Data.GetProperty("workspaceId").GetString());
        using var slot = fixture.Manager.SubscribeScoped("alice", "synthetic");
    }

    [Fact]
    public async Task Two_concurrent_sse_scopes_match_rest_and_keep_subscription_before_ready()
    {
        await using var fixture = await Fixture.StartAsync("true");
        Grant(fixture, "project-B", "alice");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var requestA = Fixture.Request("events?workspaceId=synthetic", "alice");
        using var responseA = await fixture.Client.SendAsync(requestA, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var readerA = new StreamReader(await responseA.Content.ReadAsStreamAsync(timeout.Token));
        var readyA = await ReadEventAsync(readerA, timeout.Token);
        fixture.OnStarting = () =>
        {
            fixture.OnStarting = null;
            fixture.Create("bob", "project-B");
            fixture.Create("alice", "synthetic");
            fixture.Create("alice", "denied-C");
            fixture.Create("alice", "project-B"); // Just before first byte, after subscription.
        };
        using var requestB = Fixture.Request("events?workspaceId=project-B&ownerUserId=bob", "alice");
        using var responseB = await fixture.Client.SendAsync(requestB, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var readerB = new StreamReader(await responseB.Content.ReadAsStreamAsync(timeout.Token));
        var readyB = await ReadEventAsync(readerB, timeout.Token);
        Assert.Equal("synthetic", readyA.Data.GetProperty("workspaceId").GetString());
        Assert.Equal("project-B", readyB.Data.GetProperty("workspaceId").GetString());
        Assert.True(readyA.Data.GetProperty("enabled").GetBoolean());
        Assert.True(readyB.Data.GetProperty("enabled").GetBoolean());
        using var snapshotA = await fixture.JsonAsync("sessions?workspaceId=synthetic", "alice");
        using var snapshotB = await fixture.JsonAsync("sessions?workspaceId=project-B", "alice");
        foreach (var (reader, ready, snapshot) in new[] { (readerA, readyA, snapshotA), (readerB, readyB, snapshotB) })
        {
            Assert.Equal(snapshot.RootElement.GetProperty("serverGeneration").GetGuid(), ready.Data.GetProperty("serverGeneration").GetGuid());
            var previous = ready.Data.GetProperty("version").GetInt64();
            foreach (var name in new[] { "worker", "run", "window", "tab" })
            {
                var change = await ReadEventAsync(reader, timeout.Token);
                Assert.Equal(name, change.Name);
                var id = snapshot.RootElement.GetProperty(name == "tab" ? "tabs" : name + "s")[0].GetProperty(name + "Id");
                var expected = name == "tab" ? id.GetString() : id.GetGuid().ToString("N");
                Assert.Equal(expected, change.Data.GetProperty(name + "Id").GetString());
                Assert.True(change.Data.GetProperty("version").GetInt64() > previous);
                previous = change.Data.GetProperty("version").GetInt64();
                Assert.Equal(2, change.Data.EnumerateObject().Count());
            }
        }
    }

    [Fact]
    public async Task Grant_revocation_closes_existing_sse_before_delivering_queued_identifiers()
    {
        await using var fixture = await Fixture.StartAsync("true", maxSubscriptions: 1);
        Grant(fixture, "project-B", "alice");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = Fixture.Request("events?workspaceId=project-B", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.True((await ReadEventAsync(reader, timeout.Token)).Data.GetProperty("enabled").GetBoolean());
        Grant(fixture, "project-B", "bob");
        fixture.Create("alice", "project-B");
        Assert.Null(await reader.ReadLineAsync(timeout.Token));
        using var json = await fixture.JsonAsync("sessions?workspaceId=project-B", "alice");
        AssertDisabled(json.RootElement);
        using var slot = fixture.Manager.SubscribeScoped("alice", "synthetic");
    }

    private static void Grant(Fixture fixture, string workspace, string owner)
        => fixture.App.Services.GetRequiredService<IConfiguration>()["Visual:Workspaces:" + workspace + ":Owners:0"] = owner;

    private static void AssertDisabled(JsonElement root)
    {
        Assert.False(root.GetProperty("enabled").GetBoolean());
        Assert.Equal("", root.GetProperty("workspaceId").GetString());
        Assert.Equal(0, root.GetProperty("version").GetInt64());
        foreach (var array in new[] { "workers", "runs", "windows", "tabs" })
            Assert.Empty(root.GetProperty(array).EnumerateArray());
    }

    private static async Task<(string Name, JsonElement Data)> ReadEventAsync(StreamReader reader, CancellationToken ct)
    {
        string? name = null;
        string? data = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
            if (line.Length == 0 && name is not null && data is not null)
            {
                using var json = JsonDocument.Parse(data);
                return (name, json.RootElement.Clone());
            }
        }
        throw new EndOfStreamException("Expected a workspace-scoped synthetic SSE event.");
    }
}
