using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Integration;

[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class PiTodoBackfillIntegrationTests
{
    private const string MachineId = "TEST-MACHINE";
    private readonly IntegrationDatabaseFixture _fx;

    public PiTodoBackfillIntegrationTests(IntegrationDatabaseFixture fx) => _fx = fx;

    [Fact]
    public async Task TodosEndpoint_BackfillsOneIdleSessionAndSkipsAnActiveOne()
    {
        var root = Path.Combine(Path.GetTempPath(), "owl-todo-backfill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        SeedMachine();
        var business = Create(root);
        try
        {
            var started = await business.StartSessionAsync(new StartSessionRq
            {
                MachineId = MachineId,
                Provider = "pi",
                Repo = @"C:\repo",
                Prompt = "historico",
                IdempotencyKey = "idem-backfill-" + Guid.NewGuid().ToString("N")
            });
            var id = started.Session.InternalSessionId;
            var dir = Path.Combine(root, id);
            Directory.CreateDirectory(dir);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Pi", "RpivTodo", "anon-branch.jsonl"),
                Path.Combine(dir, "session.jsonl"), overwrite: true);

            var active = await business.GetSessionTodosAsync(new GetSessionTodosRq { InternalSessionId = id });
            Assert.Null(active.Snapshot);

            await business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
            {
                InternalSessionId = id,
                Status = "Completed"
            });
            var filled = await business.GetSessionTodosAsync(new GetSessionTodosRq { InternalSessionId = id });
            var again = await business.GetSessionTodosAsync(new GetSessionTodosRq
            {
                InternalSessionId = id,
                KnownVersion = filled.Snapshot!.Version
            });

            Assert.Equal("transcript", filled.Snapshot.Source);
            Assert.Equal("Tarea anonimizada", filled.Snapshot.Items[0].Subject);
            Assert.Equal("in_progress", filled.Snapshot.Items[0].Status);
            Assert.True(again.NotModified);
            Assert.Null(again.Snapshot);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private AgentSessionBusiness Create(string piRoot)
    {
        var sender = new FakeSender();
        sender.Online.Add(MachineId);
        return new AgentSessionBusiness(
            _fx.Factory, new MachineDatabase(), new AgentSessionDatabase(), new AgentSessionAuxDatabase(),
            new AgentWorkspaceDatabase(), new AgentApiClientDatabase(), new LookupDatabase(), sender,
            new FakeLocalAgentRuntime(MachineId), FakeAgentProvider.BuildDefaultRegistry(),
            new SingleUserAgentCallerContext(), [],
            Options.Create(new AgentRuntimeOptions { PiSessionRootDir = piRoot, Todos = new AgentRuntimeOptions.AgentTodoOptions() }),
            NullLogger<AgentSessionBusiness>.Instance);
    }

    private void SeedMachine()
    {
        using var conn = new SqlConnection(_fx.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand("""
            IF NOT EXISTS (SELECT 1 FROM owl.AgentMachine WHERE MachineId = @id)
                INSERT INTO owl.AgentMachine (MachineId, OwnerUserId, DisplayName, TokenHash, IsOnline)
                VALUES (@id, N'owl', @id, N'x', 1);
            """, conn);
        cmd.Parameters.AddWithValue("@id", MachineId);
        cmd.ExecuteNonQuery();
    }

    private sealed class FakeSender : IAgentCommandSender
    {
        public readonly HashSet<string> Online = new(StringComparer.OrdinalIgnoreCase);
        public bool IsMachineOnline(string machineId) => Online.Contains(machineId);
        public Task SendStartAsync(string machineId, StartSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendMessageAsync(string machineId, SendMessageCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendStopAsync(string machineId, StopSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendCompactAsync(string machineId, CompactSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
    }
}
