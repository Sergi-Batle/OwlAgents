using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using static OwlAgents.VisualApi.Tests.VisualEndpointTests;

namespace OwlAgents.VisualApi.Tests;

public sealed class VisualSseTests
{
    [Fact]
    public async Task Ready_follows_subscription_and_concurrent_changes_are_ordered_private_metadata()
    {
        await using var fixture = await Fixture.StartAsync("true");
        fixture.OnStarting = () =>
        {
            fixture.OnStarting = null;
            fixture.Create("alice"); // Response starts AFTER CORE subscription, BEFORE ready reaches client.
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = Fixture.Request("events", "alice");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, br");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no", response.Headers.GetValues("X-Accel-Buffering").Single());
        Assert.Equal("identity", response.Content.Headers.ContentEncoding.Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("ready", ready.Name);
        using (var snapshot = await fixture.JsonAsync("sessions", "alice"))
            Assert.Equal(snapshot.RootElement.GetProperty("serverGeneration").GetGuid(), ready.Data.GetProperty("serverGeneration").GetGuid());
        var previous = ready.Data.GetProperty("version").GetInt64();
        Assert.Equal(0, previous);
        Assert.True(ready.Data.GetProperty("readOnly").GetBoolean());
        Assert.False(ready.Data.GetProperty("capture").GetProperty("allowed").GetBoolean());
        foreach (var name in new[] { "worker", "run", "window", "tab" })
        {
            var change = await ReadEventAsync(reader, timeout.Token);
            Assert.Equal(name, change.Name);
            var version = change.Data.GetProperty("version").GetInt64();
            Assert.True(version > previous);
            previous = version;
            Assert.Equal(2, change.Data.EnumerateObject().Count());
            Assert.True(change.Data.TryGetProperty(name + "Id", out _));
            foreach (var forbidden in new[] { "url", "title", "owner", "alice", "cdp", "token", "frame" })
                Assert.DoesNotContain(forbidden, change.Data.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Foreign_owner_events_are_not_delivered_even_with_owner_override_query()
    {
        await using var fixture = await Fixture.StartAsync("true");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // An authorized explicit selector is required to test actual event isolation, not a disabled feed.
        using var request = Fixture.Request("events?owner=bob&ownerUserId=bob&workspaceId=synthetic", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("ready", ready.Name);
        Assert.True(ready.Data.GetProperty("enabled").GetBoolean());
        Assert.Equal("synthetic", ready.Data.GetProperty("workspaceId").GetString());
        var foreign = fixture.Create("bob");
        var otherWorkspace = fixture.Create("alice", "different-workspace");
        var own = fixture.Create("alice");
        var worker = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("worker", worker.Name);
        Assert.Equal(own.WorkerId.ToString("N"), worker.Data.GetProperty("workerId").GetString());
        Assert.DoesNotContain(foreign.WorkerId.ToString("N"), worker.Data.GetRawText());
        Assert.DoesNotContain(otherWorkspace.WorkerId.ToString("N"), worker.Data.GetRawText());
        var run = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("run", run.Name);
        Assert.Equal(own.RunId.ToString("N"), run.Data.GetProperty("runId").GetString());
        var window = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("window", window.Name);
        Assert.Equal(own.WindowId.ToString("N"), window.Data.GetProperty("windowId").GetString());
        var tab = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("tab", tab.Name);
        using var snapshot = await fixture.JsonAsync("sessions?workspaceId=synthetic&owner=bob&ownerUserId=bob", "alice");
        Assert.Equal(snapshot.RootElement.GetProperty("tabs")[0].GetProperty("tabId").GetString(),
            tab.Data.GetProperty("tabId").GetString());
        Assert.Equal(own.RunId, snapshot.RootElement.GetProperty("runs")[0].GetProperty("runId").GetGuid());
    }

    [Theory]
    [InlineData("different-workspace")]
    [InlineData("")]
    [InlineData("synthetic&workspaceId=synthetic")]
    public async Task Denied_explicit_selector_never_subscribes_or_falls_back_to_granted_default(string selector)
    {
        await using var fixture = await Fixture.StartAsync("true", maxSubscriptions: 1);
        var own = fixture.Create("alice");
        var ungranted = fixture.Create("alice", "different-workspace");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = Fixture.Request("events?workspaceId=" + selector, "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("ready", ready.Name);
        Assert.False(ready.Data.GetProperty("enabled").GetBoolean());
        Assert.Equal("", ready.Data.GetProperty("workspaceId").GetString());
        Assert.Equal(0, ready.Data.GetProperty("version").GetInt64());
        Assert.False(ready.Data.GetProperty("capture").GetProperty("allowed").GetBoolean());
        foreach (var run in new[] { own, ungranted })
        foreach (var id in new[] { run.WorkerId, run.RunId, run.WindowId })
            Assert.DoesNotContain(id.ToString("N"), ready.Data.GetRawText(), StringComparison.OrdinalIgnoreCase);
        // A denied selector must not reserve capacity in either the default or requested scope.
        using var availableSlot = fixture.Manager.SubscribeScoped("alice", "synthetic");
    }

    [Fact]
    public async Task Workspace_without_authorization_keeps_sse_disabled_and_unsubscribed()
    {
        await using var fixture = await Fixture.StartAsync("true", maxSubscriptions: 1, authorizeWorkspace: false);
        fixture.Create("alice");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = Fixture.Request("events?workspaceId=synthetic&ownerUserId=alice", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("ready", ready.Name);
        Assert.False(ready.Data.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, ready.Data.GetProperty("version").GetInt64());
        // API did not reserve the single subscription slot when workspace auth was missing.
        using var availableSlot = fixture.Manager.SubscribeScoped("alice", "synthetic");
    }

    [Fact]
    public async Task TwoFactor_change_is_metadata_only_and_keeps_capture_denied()
    {
        await using var fixture = await Fixture.StartAsync("true");
        var run = fixture.Create("alice");
        Assert.True(fixture.Manager.TransitionRun("alice", Guid.NewGuid(), run.RunId,
            OwlAgents.Core.Services.Visual.VisualRunStatus.Open).IsSuccess);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = Fixture.Request("events", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        var previous = ready.Data.GetProperty("version").GetInt64();
        Assert.True(fixture.Manager.ObserveTab("alice", Guid.NewGuid(), new(run.RunId,
            run.BrowserEpoch, run.TargetId, run.BrowserContextId, run.LeaseId, run.Generation,
            OwlAgents.Core.Services.Visual.VisualTabStatus.TwoFactor, "login", CaptureRequested: true)).IsSuccess);
        foreach (var name in new[] { "worker", "run", "window", "tab" })
        {
            var change = await ReadEventAsync(reader, timeout.Token);
            Assert.Equal(name, change.Name);
            Assert.True(change.Data.GetProperty("version").GetInt64() > previous);
            previous = change.Data.GetProperty("version").GetInt64();
            Assert.Equal(2, change.Data.EnumerateObject().Count());
        }
        using var snapshot = await fixture.JsonAsync("sessions", "alice");
        var runData = snapshot.RootElement.GetProperty("runs")[0];
        Assert.Equal("Preserved", runData.GetProperty("status").GetString());
        Assert.Equal("AWAITING_2FA", runData.GetProperty("reasonCode").GetString());
        var tab = snapshot.RootElement.GetProperty("tabs")[0];
        Assert.Equal("TwoFactor", tab.GetProperty("status").GetString());
        Assert.Equal("DENIED_CAPTURE", tab.GetProperty("streamState").GetString());
        Assert.False(tab.GetProperty("capture").GetProperty("allowed").GetBoolean());
        Assert.Equal("NONE", tab.GetProperty("capture").GetProperty("mode").GetString());
        using var frames = Fixture.Request("tabs/" + tab.GetProperty("tabId").GetString() + "/frames", "alice");
        using var denied = await fixture.Client.SendAsync(frames, timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [Fact]
    public async Task Overflow_produces_explicit_resync_without_sensitive_content()
    {
        await using var fixture = await Fixture.StartAsync("true", eventCapacity: 4);
        fixture.OnStarting = () =>
        {
            fixture.OnStarting = null;
            fixture.Create("alice");
            fixture.Create("alice");
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = Fixture.Request("events", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("ready", (await ReadEventAsync(reader, timeout.Token)).Name);
        var resync = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("resync", resync.Name);
        Assert.Equal("CURSOR_RESET", resync.Data.GetProperty("reason").GetString());
        Assert.Equal(8, resync.Data.GetProperty("version").GetInt64());
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task Keepalive_after_fifteen_seconds_does_not_cancel_subscription(string flag)
    {
        await using var fixture = await Fixture.StartAsync(flag);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var request = Fixture.Request("events", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var ready = await ReadEventAsync(reader, timeout.Token);
        Assert.Equal("ready", ready.Name);
        Assert.Equal(flag == "true", ready.Data.GetProperty("enabled").GetBoolean());
        var started = DateTimeOffset.UtcNow;
        Assert.Equal(": keep-alive", await reader.ReadLineAsync(timeout.Token));
        Assert.True(DateTimeOffset.UtcNow - started >= TimeSpan.FromSeconds(13));
        Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
        if (flag == "true")
        {
            fixture.Create("alice");
            Assert.Equal("worker", (await ReadEventAsync(reader, timeout.Token)).Name);
        }
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task Application_stopping_cancels_stream_without_waiting_for_keepalive(string flag)
    {
        await using var fixture = await Fixture.StartAsync(flag);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = Fixture.Request("events", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("ready", (await ReadEventAsync(reader, timeout.Token)).Name);
        var next = reader.ReadLineAsync(timeout.Token).AsTask();
        fixture.App.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Null(await next.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Capacity_is_503_before_ready_and_disconnect_releases_subscription()
    {
        await using var fixture = await Fixture.StartAsync("true", maxSubscriptions: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var request = Fixture.Request("events", "alice");
        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, disconnect.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal("ready", (await ReadEventAsync(reader, timeout.Token)).Name);
        using (var second = Fixture.Request("events", "alice"))
        using (var rejected = await fixture.Client.SendAsync(second, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
            Assert.True(rejected.Headers.CacheControl?.NoStore);
            Assert.Equal(TimeSpan.FromSeconds(15), rejected.Headers.RetryAfter?.Delta);
            Assert.NotEqual("text/event-stream", rejected.Content.Headers.ContentType?.MediaType);
        }
        disconnect.Cancel();
        response.Dispose();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (true)
        {
            using var retry = Fixture.Request("events", "alice");
            using var reconnected = await fixture.Client.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (reconnected.StatusCode == HttpStatusCode.OK) break;
            Assert.True(DateTimeOffset.UtcNow < deadline, "Disconnected subscription was not released.");
            await Task.Delay(10, timeout.Token);
        }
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
        throw new EndOfStreamException("Expected an SSE event in the synthetic TestServer stream.");
    }
}
