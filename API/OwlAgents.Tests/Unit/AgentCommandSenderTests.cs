using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OwlAgents.Api.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.AgentRuntime;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class AgentCommandSenderTests
{
    [Fact]
    public async Task LocalDispatch_DoesNotInheritCompletedHttpRequestCancellation()
    {
        var runtime = new RecordingLocalRuntime();
        var lifetime = new TestHostApplicationLifetime();
        var sender = new AgentCommandSender(null!, new AgentBridgeRegistry(), runtime,
            NullLogger<AgentCommandSender>.Instance, lifetime);
        using var request = new CancellationTokenSource();

        await sender.SendStartAsync(runtime.MachineId, new StartSessionCommand(), request.Token);
        request.Cancel();

        var dispatchToken = await runtime.StartToken.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(dispatchToken.IsCancellationRequested);

        lifetime.StopApplication();
        Assert.True(dispatchToken.IsCancellationRequested);
    }

    private sealed class RecordingLocalRuntime : ILocalAgentRuntime
    {
        public TaskCompletionSource<CancellationToken> StartToken { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string MachineId => "LOCAL";
        public bool Enabled => true;
        public bool IsOnline => true;

        public Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
        {
            StartToken.TrySetResult(ct);
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(SendMessageCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopSessionAsync(StopSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task CompactSessionAsync(CompactSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task HeartbeatAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication()
        {
            _stopping.Cancel();
            _stopped.Cancel();
        }
    }
}
