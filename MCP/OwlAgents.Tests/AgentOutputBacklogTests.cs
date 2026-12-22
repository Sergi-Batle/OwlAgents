using OwlAgents.Core.Configuration;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;

namespace OwlAgents.Tests;

public sealed class AgentOutputBacklogTests
{
    [Fact]
    public async Task PoolKeepsABudgetLimitedMemberPendingAtItsDeliveredCursor()
    {
        var api = new FakeOwlApiClient().Respond<GetSessionOutputRq>("api/v1/agents/sessions/output", rq =>
        {
            var rows = Enumerable.Range(1, 7).Where(i => i > rq.AfterSeq)
                .Select(i => new SessionOutputData("s1", i, "agent", $"row-{i}", MessageId: $"m{i}")).ToArray();
            return new GetSessionOutputRs(rows, rows.LastOrDefault()?.Seq ?? rq.AfterSeq,
                Session: new AgentSessionData(InternalSessionId: "s1", Status: AgentSessionStatus.Completed, LastSeq: 7));
        });
        var service = new OwlAgentService(OwlOptions.FromEnvironment() with { AgentOutputMaxRows = 3 }, api);
        IReadOnlyList<AgentPoolCursor> pending = [new("member", "s1")];
        var delivered = new List<string>();
        while (pending.Count > 0)
        {
            var page = await service.WaitAnyPoolAsync("pool", pending, new AgentWaitOptions(TimeSpan.FromSeconds(3)));
            var ready = Assert.Single(page.Ready);
            delivered.AddRange(ready.Output!.Messages.Select(message => message.Text));
            if (ready.Output.HasMore) Assert.Equal(ready.Output.LastSeq, Assert.Single(page.Pending).AfterSeq);
            pending = page.Pending;
        }
        Assert.Equal(Enumerable.Range(1, 7).Select(i => $"row-{i}"), delivered);
    }

    [Fact]
    public async Task ASessionThatDisappearsDuringAWaitDoesNotReuseItsCachedAuthorization()
    {
        var api = new FakeOwlApiClient().Enqueue("api/v1/agents/sessions/output",
            new GetSessionOutputRs([], Session: new AgentSessionData(InternalSessionId: "s1", Status: AgentSessionStatus.Running)),
            new GetSessionOutputRs());
        var service = new OwlAgentService(OwlOptions.FromEnvironment() with { AgentPollInterval = TimeSpan.FromMilliseconds(1) }, api);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetOutputAsync(new AgentOutputRequest
        { InternalSessionId = "s1", Wait = new AgentWaitOptions(TimeSpan.FromSeconds(3)) }));
    }

    [Fact]
    public async Task RepeatedWaitReadsRequestLightDetailsAndPreserveInitialPromptAndUsage()
    {
        var api = new FakeOwlApiClient().Enqueue("api/v1/agents/sessions/output",
            new GetSessionOutputRs([], 0, new SessionUsageData(OutputTokens: 7),
                new AgentSessionData(InternalSessionId: "s1", Prompt: "original", Status: AgentSessionStatus.Running)),
            new GetSessionOutputRs([new SessionOutputData("s1", 1, Chunk: "done")], 1,
                Session: new AgentSessionData(InternalSessionId: "s1", Status: AgentSessionStatus.Completed, LastSeq: 1)));
        var result = await new OwlAgentService(OwlOptions.FromEnvironment() with { AgentPollInterval = TimeSpan.FromMilliseconds(1) }, api)
            .GetOutputAsync(new AgentOutputRequest { InternalSessionId = "s1", Wait = new AgentWaitOptions(TimeSpan.FromSeconds(3)) });
        var requests = api.BodiesOf<GetSessionOutputRq>("api/v1/agents/sessions/output");
        Assert.Null(requests[0].IncludeSessionDetails);
        Assert.False(requests[1].IncludeSessionDetails);
        Assert.Equal(0, requests[1].KnownUsageThroughSeq);
        Assert.Equal("original", result.Session!.Prompt);
        Assert.Equal(7, result.Usage!.OutputTokens);
    }

    [Fact]
    public async Task ResponseLimitReturnsARecoverableCursorWithoutSkippingRows()
    {
        var api = new FakeOwlApiClient().Respond<GetSessionOutputRq>("api/v1/agents/sessions/output", rq =>
        {
            var rows = Enumerable.Range(1, 17).Where(i => i > rq.AfterSeq).Take(rq.MaxLines)
                .Select(i => new SessionOutputData("s1", i, "agent", $"row-{i}", MessageId: $"m{i}")).ToArray();
            return new GetSessionOutputRs(rows, rows.LastOrDefault()?.Seq ?? rq.AfterSeq,
                Session: new AgentSessionData(InternalSessionId: "s1", Status: AgentSessionStatus.Completed, LastSeq: 17));
        });
        var service = new OwlAgentService(OwlOptions.FromEnvironment() with { AgentOutputMaxRows = 3 }, api);
        var delivered = new List<string>();
        long cursor = 0;
        AgentOutputResult page;
        do
        {
            page = await service.GetOutputAsync(new AgentOutputRequest
            {
                InternalSessionId = "s1", AfterSeq = cursor, Wait = new AgentWaitOptions(TimeSpan.FromSeconds(5))
            });
            Assert.True(page.LastSeq > cursor);
            Assert.InRange(page.Messages.Count, 1, 3);
            delivered.AddRange(page.Messages.Select(message => message.Text));
            cursor = page.LastSeq;
        } while (page.HasMore);
        Assert.Equal(Enumerable.Range(1, 17).Select(i => $"row-{i}"), delivered);
        Assert.Equal(17, cursor);
    }

    [Fact]
    public async Task ByteBudgetAlsoAppliesToImmediateReadsAndAtomicRowsMakeProgress()
    {
        var rows = Enumerable.Range(1, 3).Select(i => new SessionOutputData("s1", i, "agent",
            new string('x', 10000), MessageId: $"m{i}")).ToArray();
        var api = new FakeOwlApiClient().Enqueue("api/v1/agents/sessions/output",
            new GetSessionOutputRs(rows, 3, Session: new AgentSessionData(InternalSessionId: "s1", LastSeq: 3)));
        var result = await new OwlAgentService(OwlOptions.FromEnvironment() with { AgentOutputMaxBytes = 4096 }, api)
            .GetOutputAsync(new AgentOutputRequest { InternalSessionId = "s1" });
        Assert.Single(result.Messages);
        Assert.Equal(1, result.LastSeq);
        Assert.True(result.HasMore);
        Assert.True(result.ResponseLimitReached);
    }

    [Theory]
    [InlineData(501, AgentSessionStatus.Completed)]
    [InlineData(700, AgentSessionStatus.Idle)]
    [InlineData(1500, AgentSessionStatus.Stopped)]
    [InlineData(700, AgentSessionStatus.Failed)]
    public async Task RestingSessionDrainsEveryAvailablePage(int count, AgentSessionStatus status)
    {
        var api = new FakeOwlApiClient().Respond<GetSessionOutputRq>("api/v1/agents/sessions/output", rq =>
        {
            var rows = Enumerable.Range(1, count).Where(i => i > rq.AfterSeq).Take(rq.MaxLines)
                .Select(i => new SessionOutputData("s1", i, "agent", $"row-{i}", MessageId: $"m{i}")).ToArray();
            return new GetSessionOutputRs(rows, rows.LastOrDefault()?.Seq ?? rq.AfterSeq,
                Session: new AgentSessionData(InternalSessionId: "s1", Status: status, LastSeq: count));
        });
        var options = OwlOptions.FromEnvironment() with { AgentPollInterval = TimeSpan.FromSeconds(10) };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await new OwlAgentService(options, api).GetOutputAsync(new AgentOutputRequest
        {
            InternalSessionId = "s1", Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30))
        }, cancellationToken: cancellation.Token);

        Assert.Equal(count, result.LastSeq);
        Assert.Equal(count, result.Messages.Count);
        Assert.False(result.TimedOut);
        Assert.Equal((count + 499) / 500, api.Calls.Count);
    }
}
