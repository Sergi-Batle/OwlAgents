using System.Text.Json;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;
using OwlAgents.Mcp.Mcp;

namespace OwlAgents.Tests;

public sealed class OwlAgentWaitToolTests
{
    private const string Output = "api/v1/agents/sessions/output";

    [Fact]
    public async Task OnePendingWaitIgnoresThePreviousIdleAndReturnsWhenTheTurnRests()
    {
        var session = new AgentSessionData(
            InternalSessionId: "s1", Provider: "pi", Repo: @"C:\repo",
            Status: AgentSessionStatus.Idle);
        var api = new FakeOwlApiClient().Enqueue(
            Output,
            new GetSessionOutputRs([], 0, null, session),
            new GetSessionOutputRs(
                [Row(1, "haz algo", "user")], 1, null, session),
            new GetSessionOutputRs(
                [Row(2, "listo", "agent")], 2, null, session));
        var options = OwlOptions.FromEnvironment() with
        {
            AgentPollInterval = TimeSpan.FromMilliseconds(1)
        };
        // La tool de espera no toca perfiles, pero OwlTools los pide: se le da un servicio con un
        // catalogo que no existe, que solo fallaria si alguien lo llamase.
        var tools = new OwlTools(
            new OwlAgentService(options, api),
            new McpProfileService(new McpProfileOptions("missing.yaml", "missing.toml", "missing.toml")));

        var result = await tools.WaitForAgentTurn(
            internalSessionId: "s1", afterSeq: 0, waitSeconds: 1);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(3, api.Calls.Count(call => call.Path == Output));
        var payload = result.StructuredContent!.Value;
        Assert.Equal(2, payload.GetProperty("lastSeq").GetInt64());
        Assert.False(payload.GetProperty("timedOut").GetBoolean());
        Assert.Equal("Idle", payload.GetProperty("session").GetProperty("status").GetString());
        Assert.Equal("listo", payload.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    private static SessionOutputData Row(long seq, string text, string stream) =>
        new(InternalSessionId: "s1", Seq: seq, Stream: stream, Chunk: text,
            MessageId: $"m{seq}", Phase: "final");
}
