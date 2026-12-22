using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;

namespace OwlAgents.Tests;

public sealed class OwlAgentPoolTests
{
    private const string Machines = "api/v1/agents/machines";
    private const string Configs = "api/agents/configs/search";
    private const string Sessions = "api/v1/agents/sessions/search";
    private const string Start = "api/v1/agents/sessions/start";

    [Fact]
    public async Task PoolStartReturnsHandlesAndStableDerivedIdempotencyKeys()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Machines, new GetMachinesRs([new MachineData("PRIMARY", IsOnline: true, RuntimeAvailable: true)]))
            .Enqueue(Configs, PoolConfigs())
            .Enqueue(Sessions, new GetSessionsRs([]))
            .Enqueue(
                Start,
                new StartSessionRs(Session("session-a", AgentSessionStatus.Queued)),
                new StartSessionRs(Session("session-b", AgentSessionStatus.Queued)))
            // Los dos miembros confirman a la vez, asi que la confirmacion se responde por id y no
            // por orden de cola.
            .Respond<GetSessionOutputRq>("api/v1/agents/sessions/output", request =>
                new GetSessionOutputRs(
                    [], 0, null, Session(request.InternalSessionId, AgentSessionStatus.Running)));
        var service = new OwlAgentService(Options(), api);

        var result = await service.StartPoolAsync("research-pool", [
            Member("alpha", "investiga A"),
            Member("beta", "investiga B")
        ]);

        Assert.Equal(2, result.StartedCount);
        Assert.Equal(0, result.FailedCount);
        // Cada miembro confirma su arranque, y las confirmaciones corren a la vez.
        Assert.Equal(2, result.RunningCount);
        Assert.Equal(["alpha", "beta"], result.Members.Select(member => member.MemberId));
        Assert.All(result.Members, member => Assert.NotNull(member.Cursor));
        Assert.Equal(
            ["research-pool:alpha", "research-pool:beta"],
            api.BodiesOf<StartSessionRq>(Start)
                .Select(body => body.IdempotencyKey)
                .Order(StringComparer.Ordinal));
    }

    // Un agente que no existe es culpa de ese miembro, no del pool: los demas tienen que arrancar.
    [Fact]
    public async Task AnUnknownAgentFailsOnlyItsMemberNotTheWholePool()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Machines, new GetMachinesRs([new MachineData("PRIMARY", IsOnline: true, RuntimeAvailable: true)]))
            .Enqueue(Configs, PoolConfigs(), PoolConfigs())
            .Enqueue(Sessions, new GetSessionsRs([]), new GetSessionsRs([]))
            .Enqueue(Start, new StartSessionRs(Session("session-a", AgentSessionStatus.Queued)))
            .StartConfirmed("session-a");

        var result = await new OwlAgentService(Options(), api).StartPoolAsync("research-pool", [
            Member("alpha", "investiga A"),
            Member("beta", "investiga B", agent: "no-existe")
        ]);

        Assert.Equal(1, result.StartedCount);
        Assert.Equal(1, result.FailedCount);
        var failed = result.Members.Single(member => member.Start is null);
        Assert.Equal("beta", failed.MemberId);
        Assert.Contains("Unknown agent 'no-existe'", failed.Error);
    }

    [Fact]
    public async Task DuplicateMemberIdsRejectTheWholePoolBeforeStartingAnything()
    {
        var api = new FakeOwlApiClient();
        var service = new OwlAgentService(Options(), api);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.StartPoolAsync(
            "research-pool", [Member("same", "A"), Member("SAME", "B")]));

        Assert.Contains("Duplicate pool memberId", exception.Message);
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task WaitAnyTimeoutPreservesEveryPendingCursor()
    {
        var running = Session("session-running", AgentSessionStatus.Running);
        var api = new FakeOwlApiClient().Enqueue(
            "api/v1/agents/sessions/output",
            new GetSessionOutputRs([], 0, null, running));
        var service = new OwlAgentService(Options(), api);
        AgentPoolCursor[] pending =
        [
            new("one", "session-one", 3),
            new("two", "session-two", 8)
        ];

        var result = await service.WaitAnyPoolAsync(
            "research-pool", pending, new AgentWaitOptions(TimeSpan.FromMilliseconds(2)));

        Assert.True(result.TimedOut);
        Assert.Empty(result.Ready);
        Assert.Equal(pending, result.Pending);
    }

    [Fact]
    public async Task WaitAnyKeepsAReconciledIdleWithoutAgentOutputPending()
    {
        var api = new FakeOwlApiClient().Enqueue(
            "api/v1/agents/sessions/output",
            new GetSessionOutputRs([], 1, null, Session("session-one", AgentSessionStatus.Running)),
            new GetSessionOutputRs([], 1, null,
                Session("session-one", AgentSessionStatus.Idle) with { StatusReason = "reconcile" }));
        AgentPoolCursor[] pending = [new("one", "session-one", 1)];

        var result = await new OwlAgentService(Options(), api).WaitAnyPoolAsync(
            "research-pool", pending, new AgentWaitOptions(TimeSpan.FromMilliseconds(30)));

        Assert.True(result.TimedOut);
        Assert.Empty(result.Ready);
        Assert.Equal(pending, result.Pending);
        Assert.True(api.Calls.Count(call => call.Path == "api/v1/agents/sessions/output") >= 2);
    }

    [Fact]
    public async Task WaitAnyReturnsFirstReadyAndCanResumeTheRemainingPool()
    {
        var api = new PoolWaitApiClient();
        var service = new OwlAgentService(Options(), api);
        AgentPoolCursor[] pool =
        [
            new("fast", "session-fast", 4),
            new("slow", "session-slow", 11)
        ];

        var first = await service.WaitAnyPoolAsync(
            "research-pool", pool, new AgentWaitOptions(TimeSpan.FromSeconds(30)));

        var ready = Assert.Single(first.Ready);
        Assert.Equal("fast", ready.MemberId);
        Assert.Equal("respuesta fast", Assert.Single(ready.Output!.Messages).Text);
        var stillPending = Assert.Single(first.Pending);
        Assert.Equal(new AgentPoolCursor("slow", "session-slow", 11), stillPending);
        Assert.Equal(1, api.SlowCancellationCount);

        var second = await service.WaitAnyPoolAsync(
            first.PoolId, first.Pending, new AgentWaitOptions(TimeSpan.FromSeconds(30)));

        var last = Assert.Single(second.Ready);
        Assert.Equal("slow", last.MemberId);
        Assert.Equal("respuesta slow", Assert.Single(last.Output!.Messages).Text);
        Assert.Empty(second.Pending);
    }

    private static AgentPoolStartItem Member(string memberId, string prompt, string agent = "grok pi") => new()
    {
        MemberId = memberId,
        Agent = agent,
        Prompt = prompt,
        Thinking = "high",
        Repo = @"C:\repo"
    };

    private static GetAgentConfigsRs PoolConfigs() => new(
        [new AgentConfigData(6, 10, "grok", "grok pi", null, null, "pi", "xai/grok", "high")]);

    private static OwlOptions Options() => OwlOptions.FromEnvironment() with
    {
        AgentPollInterval = TimeSpan.FromMilliseconds(1)
    };

    private static AgentSessionData Session(string id, AgentSessionStatus status) =>
        new(InternalSessionId: id, Provider: "pi", Repo: @"C:\repo", Status: status);

    private sealed class PoolWaitApiClient : IOwlApiClient
    {
        private readonly TaskCompletionSource _slowStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _slowCalls;

        public int SlowCancellationCount { get; private set; }

        public Task<TResponse> GetAsync<TResponse>(string path, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task PutAsync<TRequest>(string path, TRequest body, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<TResponse> PostAsync<TRequest, TResponse>(
            string path, TRequest body, CancellationToken cancellationToken)
        {
            var request = Assert.IsType<GetSessionOutputRq>(body);
            if (request.InternalSessionId == "session-fast")
            {
                await _slowStarted.Task.WaitAsync(cancellationToken);
                return (TResponse)(object)new GetSessionOutputRs(
                    [Row("session-fast", 5, "respuesta fast")],
                    5,
                    null,
                    Session("session-fast", AgentSessionStatus.Idle));
            }

            Assert.Equal("session-slow", request.InternalSessionId);
            var call = Interlocked.Increment(ref _slowCalls);
            if (call == 1)
            {
                _slowStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    SlowCancellationCount++;
                    throw;
                }
            }

            return (TResponse)(object)new GetSessionOutputRs(
                [Row("session-slow", 12, "respuesta slow")],
                12,
                null,
                Session("session-slow", AgentSessionStatus.Idle));
        }

        private static SessionOutputData Row(string sessionId, long seq, string text) =>
            new(InternalSessionId: sessionId, Seq: seq, Stream: "agent", Chunk: text,
                MessageId: $"m-{seq}", Phase: "final");
    }
}
