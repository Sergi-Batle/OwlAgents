using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Agents.Todos;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Integration;

[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class PiTodoEventIntegrationTests
{
    private const string MachineId = "TEST-MACHINE";
    private readonly IntegrationDatabaseFixture _fx;
    private readonly AgentSessionBusiness _business;

    public PiTodoEventIntegrationTests(IntegrationDatabaseFixture fx)
    {
        _fx = fx;
        var sender = new FakeSender();
        sender.Online.Add(MachineId);
        _business = new AgentSessionBusiness(
            fx.Factory, new MachineDatabase(), new AgentSessionDatabase(), new AgentSessionAuxDatabase(),
            new AgentWorkspaceDatabase(), new AgentApiClientDatabase(), new LookupDatabase(), sender,
            new FakeLocalAgentRuntime(MachineId), FakeAgentProvider.BuildDefaultRegistry(),
            new SingleUserAgentCallerContext(), [],
            Options.Create(new AgentRuntimeOptions()), NullLogger<AgentSessionBusiness>.Instance);
        SeedMachine(fx);
    }

    [Fact]
    public async Task ToolEndSnapshot_UsesFinalSeqAndDoesNotRegress()
    {
        var started = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId,
            Repo = @"C:\repo",
            Prompt = "todos",
            IdempotencyKey = "idem-todo-" + Guid.NewGuid().ToString("N")
        });
        var id = started.Session.InternalSessionId;
        var subject = new string('S', 4500);
        var first = FullResult(subject, "pending");
        var second = FullResult("nueva", "in_progress");
        await InsertFinalAsync(id, "call-1", AgentToolRows.WithStatus(first, true)!);
        await InsertFinalAsync(id, "call-2", AgentToolRows.WithStatus(second, true)!);

        await _business.PublishSessionTodoAsync(id, "call-1", PiRpivTodoExtractor.Extract(first)!);
        await _business.PublishSessionTodoAsync(id, "call-2", PiRpivTodoExtractor.Extract(second)!);
        await _business.PublishSessionTodoAsync(id, "call-1", PiRpivTodoExtractor.Extract(first)!);

        await using var conn = await _fx.Factory.OpenAsync(CancellationToken.None);
        var row = await new AgentSessionTodoDatabase().GetAsync(conn, id, CancellationToken.None);
        Assert.NotNull(row);
        Assert.Equal("live", row.Source);
        Assert.True(row.Version > 1);
        Assert.Equal("nueva", row.ToSnapshot()!.Items[0].Subject);
        Assert.Equal("in_progress", row.ToSnapshot()!.Items[0].Status);
        Assert.DoesNotContain("truncado", row.SnapshotJson);

        var detail = await _business.GetSessionTodosAsync(new GetSessionTodosRq { InternalSessionId = id });
        Assert.False(detail.NotModified);
        Assert.Equal("nueva", detail.Snapshot!.Items[0].Subject);
        Assert.Null(detail.Snapshot.Summary!.UpdatedAt);

        var same = await _business.GetSessionTodosAsync(new GetSessionTodosRq
        {
            InternalSessionId = id,
            KnownVersion = row.Version
        });
        Assert.True(same.NotModified);
        Assert.Null(same.Snapshot);

        var listed = await new AgentSessionDatabase().GetByInternalIdAsync(conn, id, CancellationToken.None);
        Assert.Equal(row.Version, listed!.TodoSummary!.Version);
        Assert.Equal(1, listed.TodoSummary.InProgress);

        await Assert.ThrowsAnyAsync<Exception>(() => _business.GetSessionTodosAsync(
            new GetSessionTodosRq { InternalSessionId = "no-existe" }));
    }

    private async Task InsertFinalAsync(string id, string callId, string detail)
    {
        await using var conn = await _fx.Factory.OpenAsync(CancellationToken.None);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        Assert.True(await new AgentSessionDatabase().AppendOutputAsync(
            conn, tx, id, $"pi:{id}:{callId}:final", "tool", "", DateTime.UtcNow, CancellationToken.None,
            messageId: callId, phase: "final", title: "todo", detail: detail));
        await tx.CommitAsync();
    }

    private static string FullResult(string subject, string status)
        => "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"details\":{\"action\":\"update\",\"params\":{}," +
           "\"tasks\":[{\"id\":1,\"subject\":\"" + subject + "\",\"status\":\"" + status + "\"}],\"nextId\":2}}";

    private static void SeedMachine(IntegrationDatabaseFixture fx)
    {
        using var conn = new SqlConnection(fx.ConnectionString);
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
