using OwlAgents.Core.Configuration;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;

namespace OwlAgents.Tests;

public sealed class AgentQuestionWaitTests
{
    private const string Output = "api/v1/agents/sessions/output";

    [Fact]
    public async Task WaitReturnsOnPendingQuestionWithoutTreatingRunningAsIdle()
    {
        var session = new AgentSessionData(
            InternalSessionId: "s1", Provider: "pi", Repo: @"C:\repo", Status: AgentSessionStatus.Running);
        var question = new AgentQuestionData
        {
            QuestionRequestId = "q-1",
            InternalSessionId = "s1",
            Provider = "pi",
            State = "pending",
            Method = "select",
            Questions = [new AgentQuestionItemData { QuestionId = "q0", Question = "Which?" }]
        };
        var api = new FakeOwlApiClient().Enqueue(Output, new GetSessionOutputRs(
            [], 4, null, session, WaitingForInput: true, PendingQuestions: [question]));
        var service = new OwlAgentService(OwlOptions.FromEnvironment() with
        {
            AgentPollInterval = TimeSpan.FromMilliseconds(1),
            AgentWaitTimeout = TimeSpan.FromSeconds(30)
        }, api);

        var result = await service.GetOutputAsync(new AgentOutputRequest
        {
            InternalSessionId = "s1",
            AfterSeq = 4,
            RequireProgress = true,
            Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30), null, TimeSpan.FromSeconds(30))
        });

        Assert.True(result.Waited);
        Assert.True(result.WaitingForInput);
        Assert.False(result.TimedOut);
        Assert.False(result.Inactive);
        Assert.Equal(AgentSessionStatus.Running, result.Session!.Status);
        Assert.Equal("q-1", Assert.Single(result.PendingQuestions!).QuestionRequestId);
        Assert.Single(api.Calls);
    }

    [Fact]
    public async Task PoolWaitKeepsTheQuestioningMemberPending()
    {
        var session = new AgentSessionData(
            InternalSessionId: "s1", Provider: "codex", Repo: @"C:\repo", Status: AgentSessionStatus.Running);
        var api = new FakeOwlApiClient().Enqueue(Output, new GetSessionOutputRs(
            [], 2, null, session, WaitingForInput: true,
            PendingQuestions: [new AgentQuestionData { QuestionRequestId = "qx", State = "pending" }]));
        var service = new OwlAgentService(OwlOptions.FromEnvironment() with
        {
            AgentPollInterval = TimeSpan.FromMilliseconds(1)
        }, api);

        var result = await service.WaitAnyPoolAsync(
            "pool-1",
            [new AgentPoolCursor("member-a", "s1", 2)],
            new AgentWaitOptions(TimeSpan.FromSeconds(5), null, null));

        var output = Assert.Single(result.Ready).Output;
        Assert.NotNull(output);
        Assert.True(output.WaitingForInput);
        Assert.Equal("member-a", Assert.Single(result.Pending).MemberId);
        Assert.Equal(AgentSessionStatus.Running, output.Session!.Status);
    }
}
