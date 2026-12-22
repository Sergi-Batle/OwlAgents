using Microsoft.AspNetCore.Http;
using OwlAgents.Api.Agents;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class AgentOutputStreamTests
{
    [Fact]
    public async Task BacklogDrainsImmediatelyAndFlushesOncePerPage()
    {
        var http = new DefaultHttpContext();
        var body = new CountingStream();
        http.Response.Body = body;
        var calls = 0;
        var signal = new AgentOutputSignal();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await AgentSessionStream.WriteAsync(http, (rq, _) =>
        {
            calls++;
            if (rq.AfterSeq == 400) return Task.FromResult(new GetSessionOutputRs());
            var rows = Enumerable.Range((int)rq.AfterSeq + 1, 200).Select(i => new SessionOutputData
            { InternalSessionId = "s", Seq = i, Chunk = $"row-{i}", Stream = "agent" }).ToList();
            return Task.FromResult(new GetSessionOutputRs
            {
                Output = rows, LastSeq = rows[^1].Seq,
                Session = new AgentSessionData { InternalSessionId = "s", Status = SessionStatus.Completed, LastSeq = 400 }
            });
        }, signal.Subscribe("s"), "s", 0, cancellation.Token);

        Assert.Equal(3, calls);
        Assert.Equal(3, body.Flushes);
        var content = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.Equal(400, content.Split("event: output").Length - 1);
    }

    [Fact]
    public async Task SignalsAreCoalescedAndScopedToTheSession()
    {
        var signal = new AgentOutputSignal();
        using var subscription = signal.Subscribe("s");
        for (var i = 0; i < 1000; i++) signal.Pulse("other");
        using var cancellation = new CancellationTokenSource();
        var pending = subscription.WaitAsync(TimeSpan.FromMinutes(1), cancellation.Token);
        Assert.False(pending.IsCompleted);
        for (var i = 0; i < 1000; i++) signal.Pulse("s");
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private sealed class CountingStream : MemoryStream
    {
        public int Flushes { get; private set; }
        public override Task FlushAsync(CancellationToken ct) { Flushes++; return Task.CompletedTask; }
    }
}
