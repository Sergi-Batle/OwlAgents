using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PiTodoEventTests
{
    [Fact]
    public async Task ToolEnd_ExtractsTheFullSnapshotBeforeTheDetailIsCapped()
    {
        var subject = new string('S', 4500);
        var result = "{\"content\":[{\"type\":\"text\",\"text\":\"Created #1\"}],\"details\":{\"action\":\"create\",\"params\":{}," +
                     "\"tasks\":[{\"id\":1,\"subject\":\"" + subject + "\",\"activeForm\":\"guardando\",\"status\":\"in_progress\"}],\"nextId\":2}}";
        var line = "{\"type\":\"tool_execution_end\",\"toolCallId\":\"call-1\",\"toolName\":\"todo\",\"isError\":false,\"result\":" + result + "}";
        var evt = PiRpcSessionManager.ParseEventLine(line);
        Assert.NotNull(evt);

        SessionOutputEvent? published = null;
        var manager = new PiRpcSessionManager(null!, Options.Create(new AgentRuntimeOptions()),
            NullLogger<PiRpcSessionManager>.Instance)
        {
            TodoPublisher = (_, _, snapshot, _) =>
            {
                Assert.Equal(subject, snapshot.Items[0].Subject);
                Assert.Equal("guardando", snapshot.Items[0].ActiveForm);
                return Task.CompletedTask;
            }
        };
        var session = new PiRpcSessionManager.PiSession("s1", "dir", @"C:\repo")
        {
            Output = new SessionOutputWriter("s1", null, "pi", (row, _) =>
            {
                published = row;
                return Task.CompletedTask;
            })
        };

        await manager.HandleEventAsync(session, evt);

        Assert.NotNull(published);
        Assert.Equal("final", published.Phase);
        Assert.Contains("truncado", published.Detail);
        Assert.DoesNotContain(subject, published.Detail);
    }

    [Fact]
    public async Task ToolEnd_DoesNotPublishWhenTodosAreDisabled()
    {
        var called = false;
        var manager = new PiRpcSessionManager(null!, Options.Create(new AgentRuntimeOptions
        {
            Todos = new AgentRuntimeOptions.AgentTodoOptions { Enabled = false }
        }), NullLogger<PiRpcSessionManager>.Instance)
        {
            TodoPublisher = (_, _, _, _) =>
            {
                called = true;
                return Task.CompletedTask;
            }
        };
        var session = new PiRpcSessionManager.PiSession("s1", "dir", @"C:\repo")
        {
            Output = new SessionOutputWriter("s1", null, "pi", (_, _) => Task.CompletedTask)
        };
        var evt = PiRpcSessionManager.ParseEventLine(
            """{"type":"tool_execution_end","toolCallId":"call-1","toolName":"todo","result":{"details":{"tasks":[],"nextId":1}}}""");

        await manager.HandleEventAsync(session, evt);

        Assert.False(called);
    }
}
