using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.RegularExpressions;
using OwlAgents.BaseTypes.Entities.Agents;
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
public sealed class AgentUsageIntegrationTests(IntegrationDatabaseFixture fx)
{
    [Fact]
    public async Task Migration_UpgradesLegacyRows_AndCanBeAppliedTwice()
    {
        await using var conn = await fx.Factory.OpenAsync(CancellationToken.None);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        var id = Guid.NewGuid().ToString("N");
        await using (var legacy = new SqlCommand("""
            DROP INDEX UX_AgentSessionUsage_Event ON owl.AgentSessionUsage;
            ALTER TABLE owl.AgentSessionUsage DROP CONSTRAINT DF_AgentSessionUsage_CounterKind;
            ALTER TABLE owl.AgentSessionUsage DROP COLUMN CounterKind,Source,ObservedAt,EventId,TotalTokens,ContextKind,CostCounterKind;
            INSERT owl.AgentSessionUsage(InternalSessionId,Kind,InputTokens,RecordedAt)
            VALUES(@id,N'turn',42,SYSUTCDATETIME());
            """, conn, tx))
        {
            legacy.Parameters.AddWithValue("@id", id);
            await legacy.ExecuteNonQueryAsync();
        }
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "OwlAgents.Database")))
            directory = directory.Parent;
        var script = await File.ReadAllTextAsync(Path.Combine(directory!.FullName, "OwlAgents.Database", "Migrations", "120_AgentUsageObservations.sql"));
        foreach (var _ in Enumerable.Range(0, 2))
        foreach (var batch in Regex.Split(script, @"(?im)^GO\s*$").Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            await using var apply = new SqlCommand(batch, conn, tx);
            await apply.ExecuteNonQueryAsync();
        }
        await using (var check = new SqlCommand("SELECT CounterKind,Source,ObservedAt,InputTokens FROM owl.AgentSessionUsage WHERE InternalSessionId=@id", conn, tx))
        {
            check.Parameters.AddWithValue("@id", id);
            await using var reader = await check.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("delta", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
            Assert.True(reader.IsDBNull(2));
            Assert.Equal(42, reader.GetInt64(3));
        }
        await tx.RollbackAsync(); // leaves the shared disposable fixture in its original state
    }

    [Fact]
    public async Task Summary_MixesSnapshotsAndDeltasWithoutDoubleCounting_AndClearsCompactedContext()
    {
        var id = Guid.NewGuid().ToString("N");
        var start = DateTime.UtcNow.AddMinutes(-1);
        await Insert(id, "delta", 10, 0.1m, start, "legacy");
        await Insert(id, "snapshot", 100, 1m, start.AddSeconds(1), "first");
        await Insert(id, "snapshot", 200, 2m, start.AddSeconds(2), "second");
        var replay = await Insert(id, "snapshot", 200, 2m, start.AddSeconds(9), "second");
        Assert.True(replay.IsReplay);
        await Insert(id, "delta", 7, 0.2m, start.AddSeconds(3), "delta");
        await Insert(id, "snapshot", 50, 0.5m, start.AddMilliseconds(500), "out-of-order");
        await Insert(id, "context", null, null, start.AddSeconds(4), "compacted", null);
        await using var conn = await fx.Factory.OpenAsync(CancellationToken.None);
        var database = new AgentSessionAuxDatabase();
        var summary = await database.GetUsageSummaryAsync(conn, id, CancellationToken.None);
        Assert.Equal(207, summary!.InputTokens);
        Assert.Equal(2.2m, summary.CostUsd);
        Assert.Null(summary.ContextUsedTokens);
        Assert.Null(summary.ContextPercent);
        Assert.Null(summary.TotalTokens); // no synthesized sums of input/cache/output
        var history = await database.ListUsageAsync(conn, id, 0, 100, CancellationToken.None);
        Assert.Equal(6, history.Count);
        Assert.Single(history, u => u.EventId == "second");
        var tail = await database.ListUsageAsync(conn, id, history[2].UsageId, 100, CancellationToken.None);
        Assert.Equal(3, tail.Count);
        Assert.All(tail, u => Assert.True(u.UsageId > history[2].UsageId));
    }

    [Fact]
    public async Task Summary_PartialSnapshotsPreserveIndependentCounters_AndLegacyNulls()
    {
        var id = Guid.NewGuid().ToString("N");
        var time = DateTime.UtcNow.AddMinutes(-1);
        await Insert(id, "delta", 2, null, time, null);
        await Insert(id, "delta", 3, null, time.AddSeconds(1), null);
        await using var conn = await fx.Factory.OpenAsync(CancellationToken.None);
        var database = new AgentSessionAuxDatabase();
        var legacy = await database.GetUsageSummaryAsync(conn, id, CancellationToken.None);
        Assert.Equal(5, legacy!.InputTokens);
        Assert.Null(legacy.CostUsd);
        Assert.Equal("unknown", legacy.Freshness);
        await Insert(id, "snapshot", 100, 0.5m, time.AddSeconds(2), "full");
        await Insert(id, "snapshot", null, 0.7m, time.AddSeconds(3), "partial");
        var summary = await database.GetUsageSummaryAsync(conn, id, CancellationToken.None);
        Assert.Equal(100, summary!.InputTokens);
        Assert.Equal(0.7m, summary.CostUsd);
        var batch = await database.GetUsageSummariesAsync(conn, [id, "missing"], CancellationToken.None);
        Assert.Single(batch);
        Assert.Equal(summary.InputTokens, batch[id].InputTokens);
    }

    [Fact]
    public async Task Claude_DeltaTokensAndSnapshotCostUseIndependentBoundaries()
    {
        var id = Guid.NewGuid().ToString("N");
        var at = DateTime.UtcNow.AddMinutes(-1);
        await Insert(id, "delta", 10, 1m, at, "turn1", costCounter: "snapshot");
        await Insert(id, "delta", 20, 1.5m, at.AddSeconds(1), "turn2", costCounter: "snapshot");
        await using var conn = await fx.Factory.OpenAsync(CancellationToken.None);
        var usage = await new AgentSessionAuxDatabase().GetUsageSummaryAsync(conn, id, CancellationToken.None);
        Assert.Equal(30, usage!.InputTokens);
        Assert.Equal(1.5m, usage.CostUsd);
    }

    [Fact]
    public async Task ConcurrentReplay_HasOneUsageRow()
    {
        var id = Guid.NewGuid().ToString("N");
        var at = DateTime.UtcNow;
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Insert(id, "delta", 20, null, at, "same-event")));
        Assert.Single(results, r => !r.IsReplay);
        Assert.Single(results.Select(r => r.UsageId).Distinct());
        await using var conn = await fx.Factory.OpenAsync(CancellationToken.None);
        Assert.Equal(20, (await new AgentSessionAuxDatabase().GetUsageSummaryAsync(conn, id, CancellationToken.None))!.InputTokens);
    }

    [Fact]
    public async Task CapacityAndLimits_EnforceOwnerAndPagination_WithNoProviderCalls()
    {
        var owner = "usage-" + Guid.NewGuid().ToString("N");
        var business = CreateBusiness(owner);
        var other = CreateBusiness(owner + "-other");
        var first = await Start(business, owner);
        var second = await Start(business, owner);
        var foreign = await Start(other, owner + "-other");
        var at = DateTime.UtcNow;
        await business.PublishSessionUsageAsync(new SessionUsageChangedEvent
        {
            InternalSessionId = first, Source = "test", EventId = "turn", ObservedAt = at,
            CounterKind = "snapshot", InputTokens = 100, ContextUsedTokens = 190, ContextWindowTokens = 200,
            CostUsd = 0.5m
        });
        var quota = new ProviderLimitsData
        {
            Provider = "codex", Source = "test", ScopeKey = "runtime-1", ObservedAt = at, Status = "available",
            Windows = [new() { Window = "primary", UsedPercent = 85, WindowMinutes = 300, ResetsAt = at.AddHours(1) }]
        };
        await business.PublishProviderLimitsAsync([first, second, foreign], quota);
        var limits = await business.GetProviderLimitsAsync("codex", null);
        var reported = Assert.Single(limits.Providers);
        Assert.Null(reported.AccountId);
        Assert.Equal(85, reported.Windows![0].UsedPercent);
        var page = await business.GetCapacityAsync(new GetSessionsRq { Limit = 1, IncludeCompleted = true });
        Assert.Equal(2, page.Total);
        Assert.Equal(1, page.Count);
        Assert.True(page.HasMore);
        var next = await business.GetCapacityAsync(new GetSessionsRq { Limit = 1, Offset = page.NextOffset!.Value, IncludeCompleted = true });
        Assert.False(next.HasMore);
        var sessions = page.Workspaces.Concat(next.Workspaces).SelectMany(g => g.Sessions).ToList();
        Assert.DoesNotContain(sessions, s => s.InternalSessionId == foreign);
        var measured = Assert.Single(sessions, s => s.InternalSessionId == first);
        Assert.Equal("critical", measured.ContextPressure);
        Assert.Equal("high", measured.QuotaPressure);
        Assert.Equal("consider-new-session", measured.Advice);
        Assert.Null(Assert.Single(sessions, s => s.InternalSessionId == second).Usage);
        await Assert.ThrowsAsync<AgentException>(() => business.GetSessionUsageAsync(foreign, 0, 10));
        var unknown = await CreateBusiness(owner + "-empty").GetProviderLimitsAsync("codex", null);
        Assert.Equal("unknown", Assert.Single(unknown.Providers).Status);
        Assert.Null(unknown.Providers[0].Windows);
    }

    private async Task<SessionUsageData> Insert(string id, string kind, long? input, decimal? cost,
        DateTime observedAt, string? eventId, long? context = 50, string? costCounter = null)
    {
        await using var conn = await fx.Factory.OpenAsync(CancellationToken.None);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        var row = await new AgentSessionAuxDatabase().InsertUsageAsync(conn, tx, new SessionUsageData
        {
            InternalSessionId = id, CounterKind = kind, InputTokens = input, CostUsd = cost,
            CostCounterKind = costCounter,
            Source = eventId is null ? null : "test", EventId = eventId,
            ObservedAt = eventId is null ? null : observedAt, RecordedAt = observedAt,
            ContextUsedTokens = context, ContextWindowTokens = 200,
            ContextPercent = context is null ? null : 25
        }, CancellationToken.None);
        await tx.CommitAsync();
        return row;
    }

    private AgentSessionBusiness CreateBusiness(string owner)
    {
        var machine = "usage-machine-" + owner;
        // AgentMachine.MachineId is nvarchar(100); the test owner keeps it within that bound.
        using var conn = new SqlConnection(fx.ConnectionString);
        conn.Open();
        using var seed = new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM owl.AgentMachine WHERE MachineId=@machine)
            INSERT owl.AgentMachine(MachineId,OwnerUserId,DisplayName,TokenHash,IsOnline)
            VALUES(@machine,@owner,@machine,N'x',1);
            """, conn);
        seed.Parameters.AddWithValue("@machine", machine);
        seed.Parameters.AddWithValue("@owner", owner);
        seed.ExecuteNonQuery();
        return new AgentSessionBusiness(fx.Factory, new MachineDatabase(), new AgentSessionDatabase(),
            new AgentSessionAuxDatabase(), new AgentWorkspaceDatabase(), new AgentApiClientDatabase(),
            new LookupDatabase(), new Sender(), new FakeLocalAgentRuntime(machine), FakeAgentProvider.BuildDefaultRegistry(),
            new Caller(owner), [], Options.Create(new AgentRuntimeOptions()), NullLogger<AgentSessionBusiness>.Instance);
    }

    private static async Task<string> Start(AgentSessionBusiness business, string owner)
        => (await business.StartSessionAsync(new StartSessionRq
        {
            MachineId = "usage-machine-" + owner, Provider = "codex", Repo = @"C:\repo", Prompt = "usage test",
            IdempotencyKey = Guid.NewGuid().ToString("N")
        })).Session.InternalSessionId;
    private sealed class Caller(string owner) : IAgentCallerContext
    {
        public string OwnerUserId => owner;
        public string? ClientId => null;
        public bool IsAuthenticated => true;
    }
    private sealed class Sender : IAgentCommandSender
    {
        public bool IsMachineOnline(string machineId) => true;
        public Task SendStartAsync(string machineId, StartSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendMessageAsync(string machineId, SendMessageCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendStopAsync(string machineId, StopSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendCompactAsync(string machineId, CompactSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
    }
}
