using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.Codex;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class CodexTransportBackpressureTests
{
    [Fact]
    public async Task RpcResponsesAreDeliveredWhileNotificationPersistenceIsBlockedAndSpilled()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0;
        var manager = new CodexAppServerSessionManager(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AgentRuntimeOptions()), NullLogger<CodexAppServerSessionManager>.Instance)
        {
            UsagePublisher = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
                Interlocked.Increment(ref published);
            }
        };
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var threads = (ConcurrentDictionary<string, string>)typeof(CodexAppServerSessionManager)
            .GetField("_threadSessions", flags)!.GetValue(manager)!;
        threads["thread"] = "session";
        var pending = (ConcurrentDictionary<long, TaskCompletionSource<JsonElement>>)typeof(CodexAppServerSessionManager)
            .GetField("_pending", flags)!.GetValue(manager)!;
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[42] = response;
        var notification = JsonSerializer.SerializeToElement(new
        {
            method = "thread/tokenUsage/updated",
            @params = new { threadId = "thread", tokenUsage = new { total = new { inputTokens = 1, outputTokens = 1, totalTokens = 2 } } }
        });
        try
        {
            await manager.DispatchMessageAsync(notification);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            for (var i = 0; i < 500; i++) await manager.DispatchMessageAsync(notification);
            await manager.DispatchMessageAsync(JsonSerializer.SerializeToElement(new { id = 42, result = new { ok = true } }));
            var message = await response.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(message.GetProperty("result").GetProperty("ok").GetBoolean());
            Assert.Equal(0, published);
        }
        finally
        {
            release.TrySetResult();
            await manager.DisposeAsync();
        }
        Assert.Equal(501, published);
    }
}
