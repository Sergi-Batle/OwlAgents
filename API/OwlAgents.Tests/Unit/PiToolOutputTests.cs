using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PiToolOutputTests
{
    [Theory]
    [InlineData("toolcall_start")]
    [InlineData("toolcall_delta")]
    [InlineData("toolcall_end")]
    public void AssistantToolGenerationIsIgnoredWithOrWithoutIdentity(string type)
    {
        foreach (var identity in new[] { "", "toolCallId", "id" })
        {
            var payload = new Dictionary<string, object>
            {
                ["type"] = type, ["delta"] = "{\"path\":", ["name"] = "read",
                ["arguments"] = new { path = "file.cs" }
            };
            if (identity.Length > 0) payload[identity] = "call_read";
            Assert.Null(PiRpcSessionManager.ParseEventLine(JsonSerializer.Serialize(new
            {
                type = "message_update", assistantMessageEvent = payload
            })));
        }
    }

    [Fact]
    public async Task AssistantToolGenerationDoesNotAllocateMessagesOrPublishRows()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var manager = CreateManager(services);
        var rows = new ConcurrentQueue<SessionOutputEvent>();
        await using (var writer = CreateWriter(rows))
        {
            var session = new PiRpcSessionManager.PiSession("test", "test-dir", ".") { Output = writer };
            foreach (var type in new[] { "toolcall_start", "toolcall_delta", "toolcall_end" })
                await Emit(manager, session,
                    """{"type":"message_update","assistantMessageEvent":{"type":"$TYPE$","delta":"args fragment"}}""".Replace("$TYPE$", type));
            // No synthetic fallback remains even if a tool delta reaches the handler directly.
            await manager.HandleEventAsync(session, new PiEvent(PiEventKind.MessageDelta,
                Stream: "tool", Text: "args fragment", DeltaType: "toolcall_delta"));
            Assert.Null(session.CurrentAgentMessageId);
            Assert.Equal(0, session.MessageOrdinal);
        }
        Assert.Empty(rows);
    }

    [Fact]
    public async Task ReplayKeepsParallelExecutionsInputResultErrorTextAndThinking()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var manager = CreateManager(services);
        var rows = new ConcurrentQueue<SessionOutputEvent>();
        await using (var writer = CreateWriter(rows))
        {
            var session = new PiRpcSessionManager.PiSession("test", "test-dir", ".") { Output = writer };
            string[] events =
            [
                """{"type":"message_update","assistantMessageEvent":{"type":"text_delta","delta":"Hola "}}""",
                """{"type":"message_update","assistantMessageEvent":{"type":"thinking_delta","delta":"pienso"}}""",
                """{"type":"message_update","assistantMessageEvent":{"type":"toolcall_start","delta":"anonymous args"}}""",
                """{"type":"message_update","assistantMessageEvent":{"type":"toolcall_delta","toolCallId":"call_read","delta":"duplicate args"}}""",
                """{"type":"tool_execution_start","toolCallId":"call_read","toolName":"read","args":{"path":"file.cs"}}""",
                """{"type":"tool_execution_start","toolCallId":"call_bash","toolName":"bash","args":{"command":"ls"}}""",
                """{"type":"tool_execution_update","toolCallId":"call_bash","partialResult":"working"}""",
                """{"type":"tool_execution_update","toolCallId":"call_read","partialResult":"reading"}""",
                """{"type":"message_update","assistantMessageEvent":{"type":"toolcall_end","id":"call_read","arguments":"duplicate args"}}""",
                """{"type":"message_update","assistantMessageEvent":{"type":"text_delta","delta":"mundo"}}""",
                """{"type":"message_update","assistantMessageEvent":{"type":"text_end","text":"Hola mundo"}}""",
                """{"type":"message_update","assistantMessageEvent":{"type":"thinking_end","thinking":"pienso"}}""",
                """{"type":"tool_execution_end","toolCallId":"call_bash","toolName":"bash","isError":true,"result":"exit failed"}""",
                """{"type":"tool_execution_end","toolCallId":"call_read","toolName":"read","result":{"content":[{"type":"text","text":"file contents"}]}}""",
                """{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"Hola mundo"}]}}"""
            ];
            foreach (var json in events) await Emit(manager, session, json);
        }

        var tools = rows.Where(row => row.Stream is "tool" or "command").ToArray();
        Assert.Equal(new[] { "call_bash", "call_read" }, tools.Select(row => row.MessageId).Distinct().Order().ToArray());
        foreach (var call in new[] { "call_read", "call_bash" })
        {
            var execution = tools.Where(row => row.MessageId == call).ToArray();
            Assert.Equal("part", execution[0].Phase);
            Assert.False(string.IsNullOrWhiteSpace(execution[0].Title));
            Assert.Single(execution, row => row.Phase == "final");
        }
        Assert.Contains(tools, row => row.MessageId == "call_read" && row.Detail == "{\"path\":\"file.cs\"}");
        Assert.Contains(tools, row => row.MessageId == "call_bash" && row.Title == "ls" && row.Detail == "{\"command\":\"ls\"}");
        Assert.Contains(tools, row => row.MessageId == "call_bash" && row.Detail == "working");
        Assert.Contains(tools, row => row.MessageId == "call_read" && row.Detail == "reading");
        Assert.Contains(tools, row => row.MessageId == "call_read" && row.Phase == "final" && row.Detail!.Contains("file contents"));
        Assert.Contains(tools, row => row.MessageId == "call_bash" && row.Phase == "final" && row.Detail!.Contains("exit failed") && row.Detail.Contains("estado: failed"));
        Assert.DoesNotContain(rows, row => row.MessageId!.EndsWith(":toolcall", StringComparison.Ordinal) || (row.Detail?.Contains("duplicate args") ?? false));
        Assert.Equal("Hola mundo", string.Concat(rows.Where(row => row.Stream == "agent").Select(row => row.Chunk)));
        Assert.Equal("pienso", string.Concat(rows.Where(row => row.Stream == "reasoning").Select(row => row.Chunk)));
        Assert.All(rows.Where(row => row.Stream == "agent"), row => Assert.Equal("pi-msg-0", row.MessageId));
        Assert.All(rows.Where(row => row.Stream == "reasoning"), row => Assert.Equal("pi-msg-0:thinking", row.MessageId));
    }

    [Fact]
    public async Task FileExecutionStillCapturesAndConsumesItsSnapshot()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var manager = CreateManager(services);
        var rows = new ConcurrentQueue<SessionOutputEvent>();
        await using (var writer = CreateWriter(rows))
        {
            var session = new PiRpcSessionManager.PiSession("test", "test-dir", Path.GetTempPath()) { Output = writer };
            await Emit(manager, session, """{"type":"tool_execution_start","toolCallId":"call_edit","toolName":"edit","args":{"path":"pi-tool-output-test-missing/file.cs"}}""");
            await Emit(manager, session, """{"type":"message_update","assistantMessageEvent":{"type":"toolcall_delta","toolCallId":"call_edit","delta":"duplicate args"}}""");
            Assert.True(session.TryTakeTools("call_edit", out var snapshots));
            var snapshot = Assert.Single(snapshots);
            Assert.Equal("pi-tool-output-test-missing/file.cs", snapshot.Path);
            Assert.Null(snapshot.Before);
            session.RememberTool("call_edit", snapshot.Path, snapshot.Before);
            await Emit(manager, session, """{"type":"tool_execution_end","toolCallId":"call_edit","toolName":"edit","success":false,"result":"missing file"}""");
            Assert.False(session.TryTakeTools("call_edit", out _));
        }
        Assert.Empty(rows);
    }

    [Fact]
    public async Task CommandNamingDevicesAndFifosDoesNotStallTheReadLoop()
    {
        // Regresion 2026-12-11: `stat -f '%Sp %N' /dev/console` en un bash de pi bloqueaba para
        // siempre la instantanea previa dentro de ReadLoopAsync y la sesion quedaba en Running.
        if (OperatingSystem.IsWindows()) return;
        var cwd = Path.Combine(Path.GetTempPath(), "owl-pi-dev-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(cwd);
        try
        {
            var file = Path.Combine(cwd, "a.cs");
            File.WriteAllText(file, "class A {}");
            using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", [Path.Combine(cwd, "pipe.cs")]))
                await mkfifo.WaitForExitAsync();

            using var services = new ServiceCollection().BuildServiceProvider();
            await using var manager = CreateManager(services);
            var rows = new ConcurrentQueue<SessionOutputEvent>();
            await using (var writer = CreateWriter(rows))
            {
                var session = new PiRpcSessionManager.PiSession("test", "test-dir", cwd) { Output = writer };
                await Emit(manager, session, """{"type":"tool_execution_start","toolCallId":"call_stat","toolName":"bash","args":{"command":"stat -f '%Sp %N' /dev/console; ls -ld /dev/console /dev/null 'pipe.cs' 'a.cs'"}}""")
                    .WaitAsync(TimeSpan.FromSeconds(10));

                Assert.True(session.TryTakeTools("call_stat", out var snapshots));
                var snapshot = Assert.Single(snapshots);
                Assert.Equal(file, snapshot.Path);
                Assert.Equal("class A {}", snapshot.Before);

                session.RememberTool("call_stat", snapshot.Path, snapshot.Before);
                await Emit(manager, session, """{"type":"tool_execution_end","toolCallId":"call_stat","toolName":"bash","result":"crw------- /dev/console"}""")
                    .WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(session.TryTakeTools("call_stat", out _));
            }
            Assert.Contains(rows, row => row.MessageId == "call_stat" && row.Phase == "final");
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    private static PiRpcSessionManager CreateManager(ServiceProvider services)
        => new(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new AgentRuntimeOptions()),
            NullLogger<PiRpcSessionManager>.Instance);

    private static SessionOutputWriter CreateWriter(ConcurrentQueue<SessionOutputEvent> rows)
        => new("test", "test-dir", "pi", (row, _) => { rows.Enqueue(row); return Task.CompletedTask; });

    private static Task Emit(PiRpcSessionManager manager, PiRpcSessionManager.PiSession session, string json)
        => manager.HandleEventAsync(session, PiRpcSessionManager.ParseEventLine(json));
}
