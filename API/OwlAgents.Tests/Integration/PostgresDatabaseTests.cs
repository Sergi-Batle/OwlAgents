using Microsoft.Extensions.Configuration;
using Npgsql;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Database.Infrastructure;
using OwlAgents.Database.PostgreSql;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Datas.Cache;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Database.Datas.Agent;
using OwlAgents.Database.Datas.Prompt;
using Xunit;

namespace OwlAgents.Tests.Integration;

[Trait("Category", "Postgres")]
public sealed class PostgresDatabaseTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static AgentDbConnectionFactory Factory()
    {
        var cs=Environment.GetEnvironmentVariable("OWLAGENTS_POSTGRES_TEST_CONNECTION") ?? throw new InvalidOperationException("Configura OWLAGENTS_POSTGRES_TEST_CONNECTION para la base dedicada de pruebas.");
        if (!new NpgsqlConnectionStringBuilder(cs).Database!.EndsWith("_tests",StringComparison.Ordinal)) throw new InvalidOperationException("Se requiere una base terminada en _tests.");
        return new AgentDbConnectionFactory(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Database:Provider"]="PostgreSql",["ConnectionStrings:OwlAgents"]=cs }).Build());
    }
    [Fact]
    public async Task FullSchema_ConcurrentOutput_DedupSurvivesPruning_AndPortableProjections()
    {
        await using var f=Factory(); await new PostgresSchemaMigrator(f).ApplyAsync(); await new PostgresSchemaMigrator(f).ApplyAsync();
        var id=Guid.NewGuid().ToString("N"); var sessions=new AgentSessionDatabase();
        await using(var c=await f.OpenAsync())
        await using(var tx=await c.BeginTransactionAsync())
        {
            await new MachineDatabase().UpsertAsync(c,tx,id,"owl","test","hash",Ct);
            await sessions.InsertAsync(c,tx,new AgentSessionData { InternalSessionId=id,MachineId=id,OwnerUserId="owl",IdempotencyKey=id,Provider="pi",Repo="/tmp",Prompt="test",Status=SessionStatus.Running },Ct);
            await tx.CommitAsync();
        }
        try
        {
            var writes=await Task.WhenAll(Enumerable.Range(0,48).Select(async n=>
            {
                await using var c=await f.OpenAsync(); await using var tx=await c.BeginTransactionAsync();
                var inserted=await sessions.AppendOutputAsync(c,tx,id,"event-"+(n%24),"agent","message",DateTime.UtcNow,Ct);
                await tx.CommitAsync(); return inserted;
            }));
            Assert.Equal(24,writes.Count(x=>x));
            await using var conn=await f.OpenAsync();
            var rows=await sessions.ListOutputAsync(conn,id,0,100,Ct);
            Assert.Equal(Enumerable.Range(1,24).Select(n=>(long)n),rows.Select(r=>r.Seq));
            Assert.Equal(24,(await sessions.GetByInternalIdAsync(conn,id,Ct))!.LastSeq);
            var page=await sessions.ListPageAsync(conn,"owl",id,null,false,true,false,0,10,Ct);
            Assert.Single(page.Sessions); Assert.Equal("",page.Sessions[0].Prompt);
            await using(var tx=await conn.BeginTransactionAsync())
            {
                await sessions.PruneOutputAsync(conn,tx,id,3,Ct);
                Assert.False(await sessions.AppendOutputAsync(conn,tx,id,"event-0","agent","replay",DateTime.UtcNow,Ct));
                await sessions.PruneOutputRowsAsync(conn,tx,id,2,Ct);
                Assert.Equal(SessionStatus.Running,await sessions.SetStatusAsync(conn,tx,id,SessionStatus.Completed,null,DateTime.UtcNow,Ct));
                await sessions.SetStartedAsync(conn,tx,id,"native",DateTime.UtcNow,Ct);
                Assert.True(await sessions.TryBeginResumeAsync(conn,tx,id,"owl",Ct));
                await tx.CommitAsync();
            }
            Assert.Equal(2,(await sessions.ListOutputAsync(conn,id,0,100,Ct)).Count);
            Assert.Equal(id,await sessions.ResolveInternalIdByExternalSessionAsync(conn,null,"native",Ct));
            var todo=new AgentSessionTodoDatabase();
            Assert.True(await todo.UpsertAsync(conn,new() { InternalSessionId=id,Provider="pi",Source="live",Version=5,Items=[new(){Subject="task",Status="pending"}] },Ct));
            Assert.False(await todo.UpsertAsync(conn,new() { InternalSessionId=id,Provider="pi",Source="live",Version=4 },Ct));
            Assert.Equal(5,(await todo.GetAsync(conn,id,Ct))!.Version);
            Assert.Equal(1,(await sessions.GetByInternalIdAsync(conn,id,Ct))!.TodoSummary!.Pending);
            Assert.Equal(4,(await new AgentsCacheDatabase().GetAsync(conn,Ct)).AgentProviders.Count);
        }
        finally
        {
            await using var c=await f.OpenAsync(); await using var cleanup=new AgentDbCommand("DELETE FROM owl.AgentSession WHERE InternalSessionId=@id; DELETE FROM owl.AgentMachine WHERE MachineId=@id;",c);cleanup.Parameters.AddWithValue("@id",id);await cleanup.ExecuteNonQueryAsync();
        }
    }
    [Fact]
    public async Task Catalogs_Groups_Usage_Queue_Questions_Waits_AreTransactional()
    {
        await using var f=Factory();await new PostgresSchemaMigrator(f).ApplyAsync();
        await using var c=await f.OpenAsync();await using var tx=await c.BeginTransactionAsync();
        var id=Guid.NewGuid().ToString("N");var s=new AgentSessionDatabase();var aux=new AgentSessionAuxDatabase();var groups=new AgentsGroupDatabase();var lookups=new LookupDatabase();
        await new MachineDatabase().UpsertAsync(c,tx,id,"owl","test","hash",Ct);
        await s.InsertAsync(c,tx,new(){InternalSessionId=id,MachineId=id,OwnerUserId="owl",IdempotencyKey=id,Provider="pi",Repo="/tmp",Prompt="p",Status=SessionStatus.Running},Ct);
        Assert.True(await lookups.UpsertLlmTypeAsync(c,tx,3,id,id,null,Ct));
        Assert.False(await lookups.UpsertLlmTypeAsync(c,tx,3,id,id,"low,high",Ct));
        var group=await groups.InsertAsync(c,tx,"owl",id,null,"group",null,Ct);
        Assert.NotNull(await groups.GetByNameAsync(c,tx,"owl",id,Ct));
        Assert.True(await groups.UpdateAsync(c,tx,"owl",group,null,null,false,null,null,false,Ct));
        await s.LockOwnerTreeAsync(c,tx,"owl",Ct);
        Assert.True(await s.UpdateMembershipAsync(c,tx,"owl",id,group,null,"worker",null,Ct));
        Assert.NotNull(await s.GetForUpdateAsync(c,tx,id,Ct));
        Assert.Single(await s.GetAncestorChainAsync(c,tx,"owl",id,8,Ct));
        Assert.False(await groups.DeleteIfEmptyAsync(c,tx,"owl",group,Ct));
        var usage=await aux.InsertUsageAsync(c,tx,new(){InternalSessionId=id,Kind="tokens",Source="test",EventId="e1",CounterKind="delta",InputTokens=10},Ct);
        Assert.False(usage.IsReplay);
        Assert.True((await aux.InsertUsageAsync(c,tx,new(){InternalSessionId=id,Kind="tokens",Source="test",EventId="e1",InputTokens=10},Ct)).IsReplay);
        Assert.True(await aux.EnqueueInputAsync(c,tx,id,"k","text","{}",Ct));
        Assert.False(await aux.EnqueueInputAsync(c,tx,id,"k","text","{}",Ct));
        Assert.NotNull(await aux.ClaimNextInputAsync(c,tx,id,Ct));
        Assert.Null(await aux.ClaimNextInputAsync(c,tx,id,Ct));
        await new AgentQuestionDatabase().UpsertAsync(c,tx,new(){QuestionRequestId=id,InternalSessionId=id,Provider="pi",CorrelationId="c",CreatedAt=DateTime.UtcNow},Ct);
        Assert.Equal(1,await new AgentQuestionDatabase().MarkPendingLostAsync(c,tx,id,"lost",Ct));
        var waits=new AgentWaitDatabase();var wait=new AgentWaitRow{WaitId=id,OwnerUserId="owl",IdempotencyKey=id,RequestHash="h",CreatedAt=DateTime.UtcNow,UpdatedAt=DateTime.UtcNow,ExpiresAt=DateTime.UtcNow.AddHours(1)};
        await waits.InsertAsync(c,tx,wait,[],Ct);
        Assert.NotNull(await waits.GetAsync(c,tx,id,true,Ct));
        Assert.NotNull(await waits.GetByIdempotencyKeyAsync(c,tx,"owl",id,Ct));
        var evt=new AgentWaitEventRow{WaitId=id,EventId=1,Type="progressed",DedupKey="k",CreatedAt=DateTime.UtcNow};
        Assert.True(await waits.InsertEventAsync(c,tx,evt,Ct)); Assert.False(await waits.InsertEventAsync(c,tx,evt,Ct));
        Assert.Equal(10,(await aux.GetUsageSummaryAsync(c,id,Ct))!.InputTokens);
        Assert.Single(await aux.ListUsageAsync(c,id,0,20,Ct));
        await new AgentProviderLimitsDatabase().PublishAsync(c,tx,[id],new(){Provider="pi",ObservedAt=DateTime.UtcNow,ScopeKey="test"},Ct);
        Assert.Single(await new AgentProviderLimitsDatabase().ListAsync(c,"owl",null,null,[id],Ct));
        Assert.Empty(await new AgentProviderLimitsDatabase().ListAsync(c,"another-owner",null,null,[id],Ct));
        Assert.Single((await groups.ListAsync(c,"owl",id,0,20,Ct)).Groups);
        Assert.Single((await s.ListGroupMembersAsync(c,"owl",group,20,Ct)).Sessions);
        var model=(await lookups.ListLlmTypesAsync(c,3,Ct)).Single(x=>x.ModelId==id);
        var configs=new AgentConfigDatabase(); var prompts=new PromptDatabase();
        var agent=await configs.InsertAsync(c,tx,model.LlmTypeID,id,null,null,Ct);
        var prompt=await prompts.InsertPromptAsync(c,tx,id,"template",Ct);
        Assert.True(await configs.AgentExistsAsync(c,tx,agent,Ct));
        var assigned=await configs.InsertPromptAsync(c,tx,agent,prompt,Ct);
        Assert.NotNull(await configs.GetPromptByIdAsync(c,assigned,Ct));
        var presets=new AgentSessionConfigDatabase();
        var preset=await presets.InsertAsync(c,tx,id,agent,prompt,null,false,Ct);
        Assert.NotNull(await presets.GetByIdAsync(c,preset,Ct));
        var bots=new BotDatabase();var bot=await bots.InsertAsync(c,tx,id,agent,1,null,"#ffffff",Ct);
        Assert.NotNull(await bots.GetByIdAsync(c,tx,bot,Ct));
        Assert.True(await bots.DeleteAsync(c,tx,bot,Ct));
        Assert.True(await presets.DeleteAsync(c,tx,preset,Ct));
        Assert.True(await configs.DeletePromptAsync(c,tx,assigned,Ct));
        Assert.True(await prompts.DeleteByIdAsync(c,tx,prompt,Ct));
        var removed=await lookups.DeleteMissingLlmTypesAsync(c,tx,3,["keep-nothing"],Ct);
        Assert.True(removed.InUse>=1);
        await tx.RollbackAsync();
    }
    [Fact]
    public async Task WorkspaceCapacity_AndStartIdempotency_AreSerializedAcrossConnections()
    {
        await using var f=Factory(); await new PostgresSchemaMigrator(f).ApplyAsync();
        var id=Guid.NewGuid().ToString("N"); var sessions=new AgentSessionDatabase();
        await using(var c=await f.OpenAsync())
        await using(var tx=await c.BeginTransactionAsync())
        {
            await new MachineDatabase().UpsertAsync(c,tx,id,"owl","test","hash",Ct);
            await new AgentWorkspaceDatabase().InsertAsync(c,tx,new(){WorkspaceId=id,Name=id,RootPath="/tmp",MaxConcurrentSessions=2,IsEnabled=true,CreatedAt=DateTime.UtcNow},Ct);
            await tx.CommitAsync();
        }
        try
        {
            async Task<string> Start(string key)
            {
                await using var c=await f.OpenAsync(); await using var tx=await c.BeginTransactionAsync();
                var existing=await sessions.GetByIdempotencyKeyAsync(c,tx,"owl",key,Ct);
                if(existing is not null) { await tx.CommitAsync(); return existing.InternalSessionId; }
                var candidate=Guid.NewGuid().ToString("N");
                await sessions.InsertAsync(c,tx,new(){InternalSessionId=candidate,MachineId=id,WorkspaceId=id,OwnerUserId="owl",IdempotencyKey=key,Provider="pi",Repo="/tmp",Prompt="test",Status=SessionStatus.Queued},Ct);
                await tx.CommitAsync(); return candidate;
            }
            var replay=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Start(id)));
            Assert.Single(replay.Distinct());
            var admitted=await Task.WhenAll(Enumerable.Range(0,8).Select(async n=>{try { await Start(id+n); return true; } catch(InvalidOperationException) {return false;} }));
            Assert.Single(admitted,x=>x);
        }
        finally
        {
            await using var c=await f.OpenAsync();await using var cleanup=new AgentDbCommand("DELETE FROM owl.AgentSession WHERE MachineId=@id;DELETE FROM owl.AgentWorkspace WHERE WorkspaceId=@id;DELETE FROM owl.AgentMachine WHERE MachineId=@id",c);
            cleanup.Parameters.AddWithValue("@id",id);await cleanup.ExecuteNonQueryAsync();
        }
    }

}
