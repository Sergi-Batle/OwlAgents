using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PiRetryLifecycleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderErrorIsTerminalOnlyAfterPiSettles(bool recovered)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var statuses = new List<(string Status, string? Reason)>();
        await using var manager = new PiRpcSessionManager(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AgentRuntimeOptions()), NullLogger<PiRpcSessionManager>.Instance)
        {
            StatusPublisher = (_, status, reason) => { statuses.Add((status, reason)); return Task.CompletedTask; }
        };
        var session = new PiRpcSessionManager.PiSession("retry", "test-dir", ".");
        async Task Emit(string json) => await manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine(json));
        await Emit("""{"type":"agent_start"}""");
        await Emit("""{"type":"message_end","message":{"role":"assistant","stopReason":"error","errorMessage":"fetch failed"}}""");
        await Emit("""{"type":"agent_end"}""");
        Assert.True(session.TurnActive);
        Assert.False(session.TurnDone.Task.IsCompleted);
        Assert.DoesNotContain(statuses, s => s.Status == "Failed" || s.Status == "Idle");
        await Emit("""{"type":"auto_retry_start","attempt":1}""");
        session.BeginTurn(); // Sending a followUp must retain the run's error/completion state.
        if (recovered)
        {
            await Emit("""{"type":"turn_start"}""");
            await Emit("""{"type":"message_end","message":{"role":"assistant","stopReason":"stop","content":[]}}""");
            await Emit("""{"type":"auto_retry_end","success":true}""");
        }
        else await Emit("""{"type":"auto_retry_end","success":false,"finalError":"fetch failed"}""");
        Assert.True(session.TurnActive);
        Assert.False(session.TurnDone.Task.IsCompleted);
        Assert.DoesNotContain(statuses, s => s.Status == "Failed" || s.Status == "Idle");
        await Emit("""{"type":"agent_settled"}""");
        Assert.Equal(recovered ? "Idle" : "Failed", statuses.Last().Status);
        Assert.Equal(recovered ? null : "fetch failed", statuses.Last().Reason);
        Assert.False(session.TurnActive);
        Assert.True(session.TurnDone.Task.IsCompleted);
    }
}
