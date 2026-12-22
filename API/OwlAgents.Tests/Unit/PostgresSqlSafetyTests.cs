using System.Data.Common;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PostgresSqlSafetyTests
{
    [Fact]
    public async Task WebhookDeleteHasFromAndRetainsBothIdentityPredicates()
    {
        var db = new RecordingAgentDb();
        await using var tx = await db.BeginTransactionAsync();
        Assert.True(await new AgentWebhookDatabase().DeleteOwnedAsync(db, tx, "hook", "owner", default));
        var cmd = Assert.Single(db.Commands);
        Assert.Equal("DELETE FROM owl.AgentWebhook WHERE WebhookId=@id AND OwnerUserId=@owner;", cmd.CommandText);
        Assert.Equal("hook", cmd.Value("@id"));
        Assert.Equal("owner", cmd.Value("@owner"));
    }

    [Fact]
    public void WaitCoordinatorEvaluatesNullCheckpointsFirstOnlyOnPostgres()
    {
        var pg = AgentWaitDatabase.OpenWaitIdsSql(true);
        Assert.Contains("ORDER BY LastEvaluatedAt ASC NULLS FIRST, WaitId ASC LIMIT @batch", pg);
        var sql = AgentWaitDatabase.OpenWaitIdsSql(false);
        Assert.Contains("SELECT TOP (@batch)", sql);
        Assert.Contains("ORDER BY LastEvaluatedAt ASC, WaitId ASC", sql);
        Assert.DoesNotContain("NULLS FIRST", sql);
    }

    [Theory]
    [InlineData(10L, 5L, false)]
    [InlineData(5L, 10L, true)]
    public async Task ConcurrentFirstTodoWritesAcquireLockBeforeReadAndNeverRegress(long firstVersion, long secondVersion, bool secondApplied)
    {
        using var gate = new SemaphoreSlim(1);
        var firstLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long? version = null;
        var attempts = 0;
        var reads = 0;
        var writes = 0;
        RecordingAgentDb Connection() => new()
        {
            NonQuery = async command =>
            {
                if (command.CommandText.Contains("pg_advisory_xact_lock"))
                {
                    Assert.Equal("todo:session", command.Value("@resource"));
                    var attempt = Interlocked.Increment(ref attempts);
                    if (attempt == 2) secondAttempt.SetResult();
                    await gate.WaitAsync();
                    command.Transaction!.OnRelease.Add(() => gate.Release());
                    if (attempt == 1) { firstLocked.SetResult(); await resumeFirst.Task; }
                    return 1;
                }
                Assert.Contains("WHERE EXCLUDED.Version > AgentSessionTodo.Version OR AgentSessionTodo.Source = 'none'", command.CommandText);
                var incoming = (long)command.Value("@version")!;
                if (version.HasValue && incoming <= version) return 0;
                version = incoming;
                writes++;
                return 1;
            },
            Reader = command =>
            {
                Assert.Equal(0, gate.CurrentCount);
                reads++;
                Assert.Contains("FOR UPDATE", command.CommandText);
                return version.HasValue
                    ? RecordingAgentDb.Rows(["Source", "Version"], ["live", version.Value])
                    : RecordingAgentDb.Rows(["Source", "Version"]);
            }
        };
        var one = Connection();
        var two = Connection();
        var first = AgentSessionTodoDatabase.UpsertTransactionAsync(one, Todo(firstVersion), true, default);
        await firstLocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = AgentSessionTodoDatabase.UpsertTransactionAsync(two, Todo(secondVersion), true, default);
        await secondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, reads); // Neither the missing-row read nor first insert can bypass the lock.
        Assert.False(second.IsCompleted);
        resumeFirst.SetResult();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(secondApplied, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(10, version);
        Assert.Equal(2, reads);
        Assert.Equal(secondApplied ? 2 : 1, writes);
        Assert.Equal(1, gate.CurrentCount);
        Assert.All(new[] { one, two }, db => Assert.Contains("pg_advisory_xact_lock", db.Commands[0].CommandText));
    }

    [Fact]
    public async Task AtomicUpsertPredicateRejectsStaleVersionEvenIfReadSawNoRow()
    {
        var db = new RecordingAgentDb
        {
            NonQuery = command =>
            {
                if (command.CommandText.Contains("pg_advisory_xact_lock")) return Task.FromResult(1);
                Assert.Contains("WHERE EXCLUDED.Version > AgentSessionTodo.Version OR AgentSessionTodo.Source = 'none'", command.CommandText);
                Assert.Equal(5L, command.Value("@version"));
                return Task.FromResult(0); // An already committed version 10 wins at ON CONFLICT.
            }
        };
        Assert.False(await AgentSessionTodoDatabase.UpsertTransactionAsync(db, Todo(5), true, default));
    }

    [Fact]
    public async Task TodoFailureRollsBackWithoutAcquiringAnotherLockOrMaskingFailure()
    {
        var rollback = 0;
        var expected = new InvalidOperationException("offline failure");
        var db = new RecordingAgentDb
        {
            Reader = _ => throw expected,
            RolledBack = _ => rollback++
        };
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentSessionTodoDatabase.UpsertTransactionAsync(db, Todo(1), true, default));
        Assert.Same(expected, actual);
        Assert.Equal(1, rollback);
        Assert.Single(db.Commands, c => c.CommandText.Contains("pg_advisory_xact_lock"));
    }

    [Fact]
    public async Task SqlServerRetainsRangeLocksAndNoPostgresSql()
    {
        var db = new RecordingAgentDb();
        Assert.True(await AgentSessionTodoDatabase.UpsertTransactionAsync(db, Todo(1), false, default));
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK)", db.Commands[0].CommandText);
        Assert.Contains("MERGE owl.AgentSessionTodo", db.Commands[1].CommandText);
        Assert.Contains(AgentSessionTodoDatabase.ReplacePredicate, db.Commands[1].CommandText);
        Assert.DoesNotContain(db.Commands, c => c.CommandText.Contains("pg_advisory"));
    }

    private static AgentSessionTodoWrite Todo(long version) => new()
    { InternalSessionId = "session", Provider = "pi", Source = "live", Version = version };
}
