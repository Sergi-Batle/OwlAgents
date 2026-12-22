using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Codex;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class CodexThreadResourceLifecycleTests
{
    [Theory]
    [InlineData("completed", "Completed")]
    [InlineData("interrupted", "Stopped")]
    [InlineData("failed", "Failed")]
    public async Task FinishedTurnReleasesOnlyItsResourcesAfterPublishingFinalStatus(string status, string expected)
    {
        await using var host = new Host();
        host.AddSession("finished", "turn-one");
        host.AddSession("busy", "turn-two");

        await host.CompleteAsync("finished", "turn-one", status);

        Assert.Equal([expected], host.Statuses);
        Assert.Equal(["thread/unsubscribe:finished"], host.Requests);
        Assert.False(host.Sessions.Contains("finished"));
        Assert.False(host.ThreadSessions.ContainsKey("finished"));
        Assert.Equal("turn-two", host.ActiveTurns["busy"]);
        Assert.True(host.Sessions.Contains("busy"));
    }

    [Fact]
    public async Task OldCompletionCannotClearOrUnsubscribeANewerTurn()
    {
        await using var host = new Host();
        host.AddSession("thread", "new-turn");

        await host.CompleteAsync("thread", "old-turn");

        Assert.Empty(host.Statuses);
        Assert.Empty(host.Requests);
        Assert.Equal("new-turn", host.ActiveTurns["thread"]);
        Assert.True(host.Sessions.Contains("thread"));
    }

    [Fact]
    public async Task ManyCompletedBatchesDoNotAccumulateSubscriptionsWhileAnotherTurnContinues()
    {
        await using var host = new Host();
        host.AddSession("long-running", "busy-turn");
        for (var batch = 0; batch < 20; batch++)
        {
            for (var member = 0; member < 3; member++) host.AddSession($"batch-{batch}-{member}", "turn");
            for (var member = 0; member < 3; member++) await host.CompleteAsync($"batch-{batch}-{member}", "turn");
            Assert.Single(host.Subscriptions);
            Assert.Single(host.Sessions);
            Assert.Equal("busy-turn", host.ActiveTurns["long-running"]);
        }
        Assert.Equal(60, host.Requests.Count);
    }

    [Fact]
    public async Task ResumeWaitsForTheCloseEventAndReusesThePersistedThread()
    {
        await using var host = new Host();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ClosingThreads["thread"] = closed;
        var resume = host.EnsureSessionAsync("session", "thread");
        Assert.False(resume.IsCompleted);
        Assert.Empty(host.Requests);

        await host.Manager.DispatchMessageAsync(JsonSerializer.SerializeToElement(new
        {
            method = "thread/closed", @params = new { threadId = "thread" }
        }));
        await resume.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(["thread/resume:thread"], host.Requests);
        Assert.Equal("session", host.ThreadSessions["thread"]);
        Assert.True(host.Subscriptions.ContainsKey("thread"));
    }

    [Fact]
    public async Task FailedUnsubscribeRemainsAvailableForTheNextIdleSweep()
    {
        await using var host = new Host { RejectUnsubscribe = true };
        host.AddSession("thread", "turn");
        await host.CompleteAsync("thread", "turn");
        Assert.True(host.Subscriptions.ContainsKey("thread"));
        Assert.True(host.Sessions.Contains("thread"));
        Assert.Empty(host.ClosingThreads);

        host.RejectUnsubscribe = false;
        await host.Manager.SweepIdleAsync(TimeSpan.FromHours(1));

        Assert.Empty(host.Subscriptions);
        Assert.Empty(host.Sessions);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task UntrackedChildCompletionDoesNotUnsubscribeSomeoneElsesThread()
    {
        await using var host = new Host();
        host.ActiveTurns["child"] = "turn";
        await host.CompleteAsync("child", "turn");
        Assert.Empty(host.Requests);
        Assert.Empty(host.ActiveTurns);
    }

    [Fact]
    public async Task NativeTurnAlsoReleasesItsOwnedSubscription()
    {
        await using var host = new Host();
        host.ActiveTurns["native"] = "turn";
        host.Subscriptions["native"] = 0;
        await host.CompleteAsync("native", "turn");
        Assert.Equal(["thread/unsubscribe:native"], host.Requests);
        Assert.Empty(host.Statuses);
        Assert.Empty(host.Subscriptions);
    }

    [Fact]
    public async Task CloseSignalBypassesBlockedNotificationPersistence()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new Host(async (_, _) => { entered.TrySetResult(); await release.Task; });
        host.ThreadSessions["usage-thread"] = "session";
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ClosingThreads["finished-thread"] = closed;
        try
        {
            await host.Manager.DispatchMessageAsync(JsonSerializer.SerializeToElement(new
            {
                method = "thread/tokenUsage/updated", @params = new { threadId = "usage-thread" }
            }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await host.Manager.DispatchMessageAsync(JsonSerializer.SerializeToElement(new
            {
                method = "thread/closed", @params = new { threadId = "finished-thread" }
            }));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(release.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task FinalStatusFailureStillReleasesTheFinishedThreadsResources()
    {
        await using var host = new Host { RejectStatus = true };
        host.AddSession("thread", "turn");
        await Assert.ThrowsAsync<IOException>(() => host.CompleteAsync("thread", "turn"));
        Assert.Equal(["thread/unsubscribe:thread"], host.Requests);
        Assert.Empty(host.Subscriptions);
    }

    private sealed class Host : IAsyncDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        private readonly RpcWriter _writer;
        public CodexAppServerSessionManager Manager { get; }
        public List<string> Requests { get; } = [];
        public List<string> Statuses { get; } = [];
        public bool RejectUnsubscribe { get; set; }
        public bool RejectStatus { get; set; }
        public IDictionary Sessions => Field<IDictionary>("_sessions");
        public ConcurrentDictionary<string, string> ThreadSessions => Field<ConcurrentDictionary<string, string>>("_threadSessions");
        public ConcurrentDictionary<string, string> ActiveTurns => Field<ConcurrentDictionary<string, string>>("_activeThreadTurns");
        public ConcurrentDictionary<string, byte> Subscriptions => Field<ConcurrentDictionary<string, byte>>("_subscribedThreads");
        public ConcurrentDictionary<string, TaskCompletionSource> ClosingThreads => Field<ConcurrentDictionary<string, TaskCompletionSource>>("_closingThreads");

        public Host(Func<SessionUsageChangedEvent, CancellationToken, Task>? usagePublisher = null)
        {
            Manager = new(_services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new AgentRuntimeOptions()),
                NullLogger<CodexAppServerSessionManager>.Instance)
            {
                UsagePublisher = usagePublisher,
                StatusPublisher = (status, _) =>
                {
                    if (RejectStatus) throw new IOException("Simulated persistence outage");
                    Statuses.Add(status.Status);
                    return Task.CompletedTask;
                }
            };
            _writer = new RpcWriter(RespondAsync);
            typeof(CodexAppServerSessionManager).GetField("_stdin", Flags)!.SetValue(Manager, _writer);
        }

        public void AddSession(string thread, string turn)
        {
            var state = typeof(CodexAppServerSessionManager).GetMethod("CreateSessionState", Flags)!
                .Invoke(Manager, [thread, thread, "."])!;
            state.GetType().GetProperty("ActiveTurnId")!.SetValue(state, turn);
            Sessions[thread] = state;
            ThreadSessions[thread] = thread;
            ActiveTurns[thread] = turn;
            Subscriptions[thread] = 0;
        }

        public Task CompleteAsync(string thread, string turn, string status = "completed")
            => Manager.HandleNotificationAsync("turn/completed", JsonSerializer.SerializeToElement(new
            {
                @params = new { threadId = thread, turn = new { id = turn, status } }
            }));

        public Task EnsureSessionAsync(string session, string thread)
            => (Task)typeof(CodexAppServerSessionManager).GetMethod("EnsureSessionAsync", Flags)!
                .Invoke(Manager, [session, thread, CancellationToken.None])!;

        private T Field<T>(string name) => (T)typeof(CodexAppServerSessionManager).GetField(name, Flags)!.GetValue(Manager)!;

        private async Task RespondAsync(JsonElement request)
        {
            var method = request.GetProperty("method").GetString()!;
            var thread = request.GetProperty("params").GetProperty("threadId").GetString()!;
            Requests.Add($"{method}:{thread}");
            if (method == "thread/unsubscribe" && ThreadSessions.ContainsKey(thread) && !RejectStatus) Assert.NotEmpty(Statuses);
            object response = method == "thread/unsubscribe" && RejectUnsubscribe
                ? new { id = request.GetProperty("id").GetInt64(), error = new { code = -32603, message = "Temporary failure" } }
                : new { id = request.GetProperty("id").GetInt64(), result = new { status = "unsubscribed" } };
            await Manager.DispatchMessageAsync(JsonSerializer.SerializeToElement(response));
            if (method == "thread/unsubscribe" && !RejectUnsubscribe)
                await Manager.DispatchMessageAsync(JsonSerializer.SerializeToElement(new
                {
                    method = "thread/closed", @params = new { threadId = thread }
                }));
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.DisposeAsync();
            await _writer.DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    private sealed class RpcWriter(Func<JsonElement, Task> respond) : StreamWriter(new MemoryStream())
    {
        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
            => respond(JsonSerializer.Deserialize<JsonElement>(buffer.Span));
    }
}
