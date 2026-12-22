using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Tests.Fakes;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Database.Datas.Agents;
using Xunit;

namespace OwlAgents.Tests.Integration;

// Test 7: maquina de estados de AgentSessionBusiness (fuente de verdad persistida). Idempotencia (misma
// IdempotencyKey no crea 2 filas) + transiciones de estado (Queued->Running->Completed marca EndedAt y
// notifica a los observers solo en transiciones reales). El bridge va mockeado (sin CLI).
[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class AgentSessionBusinessTests
{
    private const string MachineId = "TEST-MACHINE";

    private readonly IntegrationDatabaseFixture _fx;
    private readonly FakeSender _sender = new();
    private readonly FakeSessionObserver _observer = new();
    private readonly AgentSessionBusiness _business;

    public AgentSessionBusinessTests(IntegrationDatabaseFixture fx)
    {
        _fx = fx;
        _sender.Online.Add(MachineId);
        var options = Options.Create(new AgentRuntimeOptions());
        _business = new AgentSessionBusiness(
            fx.Factory, new MachineDatabase(), new AgentSessionDatabase(), new AgentSessionAuxDatabase(), new AgentWorkspaceDatabase(),
            new AgentApiClientDatabase(), new LookupDatabase(), _sender,
            new FakeLocalAgentRuntime(MachineId),
            FakeAgentProvider.BuildDefaultRegistry(),
            new SingleUserAgentCallerContext(),
            [_observer],
            options, NullLogger<AgentSessionBusiness>.Instance);
        ResetAgentTables(fx);
        SeedMachine(fx);
    }

    [Fact]
    public async Task StreamProjectionOmitsLargeDetailsAndKnownUsageCheckpointSkipsTheAggregate()
    {
        var prompt = new string('p', 16384);
        var started = await _business.StartSessionAsync(new StartSessionRq
        { MachineId = MachineId, Repo = @"C:\repo", Prompt = prompt, IdempotencyKey = "performance-read" });
        var id = started.Session.InternalSessionId;
        await _business.PublishSessionUsageAsync(new SessionUsageChangedEvent
        {
            InternalSessionId = id, CounterKind = "delta", Source = "test", EventId = "usage-1", OutputTokens = 10
        });
        var full = await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id });
        Assert.Equal(prompt, full.Session!.Prompt);
        Assert.Equal(10, full.UsageSummary!.OutputTokens);
        var stream = await _business.GetSessionStreamOutputAsync(new GetSessionOutputRq { InternalSessionId = id });
        Assert.Equal("", stream.Session!.Prompt);
        Assert.Null(stream.Session.Metadata);
        Assert.Null(stream.UsageSummary);
        Assert.Equal(full.LastSeq, stream.LastSeq);
        var unchanged = await _business.GetSessionOutputAsync(new GetSessionOutputRq
        { InternalSessionId = id, KnownUsageThroughSeq = full.Session.LastSeq, IncludeSessionDetails = false });
        Assert.Null(unchanged.UsageSummary);
        Assert.Equal("", unchanged.Session!.Prompt);
        await _business.PublishSessionUsageAsync(new SessionUsageChangedEvent
        {
            InternalSessionId = id, CounterKind = "delta", Source = "test", EventId = "usage-2", OutputTokens = 5
        });
        var changed = await _business.GetSessionOutputAsync(new GetSessionOutputRq
        { InternalSessionId = id, KnownUsageThroughSeq = full.Session.LastSeq });
        Assert.Equal(15, changed.UsageSummary!.OutputTokens);
    }

    [Fact]
    public async Task ChangeFeed_PublishesEveryRealTransitionForTheSessionLists()
    {
        var feed = new AgentSessionChangeFeed();
        var business = new AgentSessionBusiness(
            _fx.Factory, new MachineDatabase(), new AgentSessionDatabase(), new AgentSessionAuxDatabase(), new AgentWorkspaceDatabase(),
            new AgentApiClientDatabase(), new LookupDatabase(), _sender,
            new FakeLocalAgentRuntime(MachineId),
            FakeAgentProvider.BuildDefaultRegistry(),
            new SingleUserAgentCallerContext(),
            [_observer],
            Options.Create(new AgentRuntimeOptions()), NullLogger<AgentSessionBusiness>.Instance,
            changes: feed);
        using var subscription = feed.Subscribe(SingleUserAgentCallerContext.DefaultOwner);

        var start = await business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "haz algo", IdempotencyKey = "idem-feed"
        });
        var id = start.Session.InternalSessionId;
        await business.OnSessionStartedAsync(new SessionStartedEvent
            { InternalSessionId = id, ExternalSessionId = "external-feed", StartedAt = DateTime.UtcNow });
        // Reconcile repetido del worker: sin transicion real no llega a las listas.
        await business.OnReconcileAsync(new ReconcileSessionsEvent
        {
            MachineId = MachineId, RuntimeAvailable = true, Ts = DateTime.UtcNow,
            Sessions = [new ReconcileSessionItem { InternalSessionId = id, Status = "Running" }]
        });
        await business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
            { InternalSessionId = id, Status = "Completed" });
        await business.SendMessageAsync(new SendSessionMessageRq
            { InternalSessionId = id, Message = "continua", IdempotencyKey = "feed-resume" });

        var statuses = new List<(SessionStatus? Previous, SessionStatus Status)>();
        while (subscription.Reader.TryRead(out var change))
        {
            Assert.Equal(id, change.Session!.InternalSessionId);
            statuses.Add((change.PreviousStatus, change.Session.Status));
        }
        Assert.Equal(
        [
            (null, SessionStatus.Queued),
            (SessionStatus.Queued, SessionStatus.Running),
            (SessionStatus.Running, SessionStatus.Completed),
            (SessionStatus.Completed, SessionStatus.Starting)
        ], statuses);
    }

    [Fact]
    public async Task StartSession_SameIdempotencyKey_DoesNotCreateSecondRow()
    {
        var rq = new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "haz algo", IdempotencyKey = "idem-abc"
        };

        var first = await _business.StartSessionAsync(rq);
        var second = await _business.StartSessionAsync(rq);

        Assert.Equal(first.Session.InternalSessionId, second.Session.InternalSessionId);
        Assert.Equal(1, await CountSessionsByIdemAsync("idem-abc"));
        // El comando StartSession se despacha solo una vez (el replay idempotente no relanza).
        Assert.Equal(1, _sender.StartCount);
    }

    // El MachineId solo hace falta para mandar el agente a OTRA maquina. Sin el, la sesion arranca
    // donde se pide: en el runtime local de esta API. Antes fallaba con "MachineId es obligatorio" y
    // obligaba a que cada cliente averiguara el nombre del PC antes de poder arrancar nada.
    [Fact]
    public async Task StartSession_WithoutMachineId_RunsOnTheLocalMachine()
    {
        var started = await _business.StartSessionAsync(new StartSessionRq
        {
            Repo = @"C:\repo", Prompt = "haz algo", IdempotencyKey = "idem-sin-maquina"
        });

        Assert.Equal(MachineId, started.Session.MachineId);
        Assert.Equal(MachineId, Assert.Single(_sender.Starts).MachineId);
    }

    // Y si se nombra una maquina, manda la nombrada: la resolucion es un defecto, no una imposicion.
    [Fact]
    public async Task StartSession_WithAnExplicitMachineIdKeepsIt()
    {
        var started = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "haz algo", IdempotencyKey = "idem-con-maquina"
        });

        Assert.Equal(MachineId, started.Session.MachineId);
    }

    [Fact]
    public async Task CreateWorkspace_PersistsTrimmedEnabledWorkspaceAndListsIt()
    {
        await using (var schemaConnection = await _fx.Factory.OpenAsync())
        await using (var schemaCommand = new SqlCommand(
            "SELECT OBJECT_ID(N'owl.ProjectMCPs', N'U');", schemaConnection))
            Assert.NotEqual(DBNull.Value, await schemaCommand.ExecuteScalarAsync());

        var mcpIds = (await _business.GetMcpsAsync()).Mcps.Take(2).Select(mcp => mcp.McpID).ToList();
        var created = await _business.CreateWorkspaceAsync(new CreateAgentWorkspaceRq
        {
            Name = "  Proyecto de prueba  ",
            RootPath = @"  C:\work\temporal\..\proyecto-prueba  ",
            McpIds = mcpIds
        });

        Assert.Equal("Proyecto de prueba", created.Data.Name);
        Assert.Equal(@"C:\work\proyecto-prueba", created.Data.RootPath);
        Assert.Equal(32, created.Data.WorkspaceId.Length);
        Assert.True(created.Data.IsEnabled);
        Assert.Equal(0, created.Data.MaxConcurrentSessions);
        Assert.Equal(mcpIds, created.Data.McpIds);

        var listed = await _business.GetWorkspacesAsync();
        var persisted = Assert.Single(listed.Workspaces,
            workspace => workspace.WorkspaceId == created.Data.WorkspaceId);
        Assert.Equal(created.Data.Name, persisted.Name);
        Assert.Equal(created.Data.RootPath, persisted.RootPath);
        Assert.Equal(mcpIds, persisted.McpIds);
    }

    [Theory]
    [InlineData(null, @"C:\work")]
    [InlineData("", @"C:\work")]
    [InlineData("Proyecto", null)]
    [InlineData("Proyecto", "  ")]
    [InlineData("Proyecto", @"proyecto-relativo")]
    public async Task CreateWorkspace_RequiresNameAndRootPath(string? name, string? rootPath)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _business.CreateWorkspaceAsync(new CreateAgentWorkspaceRq { Name = name, RootPath = rootPath }));
    }

    [Fact]
    public async Task CreateWorkspace_RejectsInvalidRootPath()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _business.CreateWorkspaceAsync(new CreateAgentWorkspaceRq
            {
                Name = "Proyecto",
                RootPath = "C:\\work\\invalid\0path"
            }));
    }

    [Fact]
    public async Task UpdateAndDeleteWorkspace_ChangesThenRemovesWorkspace()
    {
        var mcps = (await _business.GetMcpsAsync()).Mcps.Take(3).ToList();
        var created = await _business.CreateWorkspaceAsync(new CreateAgentWorkspaceRq
        {
            Name = "Proyecto original",
            RootPath = @"C:\work\original",
            McpIds = mcps.Take(2).Select(mcp => mcp.McpID).ToList()
        });

        var updated = await _business.UpdateWorkspaceAsync(created.Data.WorkspaceId,
            new UpdateAgentWorkspaceRq
            {
                Name = "  Proyecto editado  ",
                RootPath = @"C:\work\temporal\..\editado",
                McpIds = [mcps[2].McpID]
            });

        Assert.Equal(created.Data.WorkspaceId, updated.Data.WorkspaceId);
        Assert.Equal("Proyecto editado", updated.Data.Name);
        Assert.Equal(@"C:\work\editado", updated.Data.RootPath);
        Assert.Equal(new[] { mcps[2].McpID }, updated.Data.McpIds);

        await _business.DeleteWorkspaceAsync(created.Data.WorkspaceId);
        var listed = await _business.GetWorkspacesAsync(includeDisabled: true);
        Assert.DoesNotContain(listed.Workspaces,
            workspace => workspace.WorkspaceId == created.Data.WorkspaceId);
    }

    [Fact]
    public async Task DeleteWorkspace_WithAssociatedSession_IsRejected()
    {
        var created = await _business.CreateWorkspaceAsync(new CreateAgentWorkspaceRq
        {
            Name = "Proyecto en uso",
            RootPath = @"C:\work\proyecto-en-uso"
        });
        await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId,
            WorkspaceId = created.Data.WorkspaceId,
            Prompt = "haz algo",
            IdempotencyKey = "workspace-in-use"
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _business.DeleteWorkspaceAsync(created.Data.WorkspaceId));
        Assert.Contains("sesiones asociadas", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RichInput_PersistsAttachmentAndKeepsBase64OutOfHistory()
    {
        var bytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        var base64 = Convert.ToBase64String(bytes);
        var started = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", IdempotencyKey = "rich-start",
            Input =
            [
                new AgentInputItemData { Type = "text", Text = "mira" },
                new AgentInputItemData { Type = "image", Name = "capture.png", MimeType = "image/png", DataBase64 = base64 }
            ]
        });

        var image = Assert.Single(Assert.Single(_sender.Starts).Input, item => item.Type == "image");
        Assert.False(string.IsNullOrWhiteSpace(image.AttachmentId));
        var attachment = await _business.GetAttachmentAsync(started.Session.InternalSessionId,
            image.AttachmentId!);
        Assert.Equal(bytes, attachment.Content);
        var output = await _business.GetSessionOutputAsync(new GetSessionOutputRq
        {
            InternalSessionId = started.Session.InternalSessionId
        });
        var user = Assert.Single(output.Output, item => item.Stream == "user");
        Assert.Contains(image.AttachmentId!, user.Detail);
        Assert.DoesNotContain(base64, user.Detail);
    }

    [Fact]
    public async Task FollowUpQueue_DispatchesFifoOneItemPerIdleTransition()
    {
        var started = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "queue-start"
        });
        var id = started.Session.InternalSessionId;
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
            { InternalSessionId = id, Status = "Running" });
        await _business.SendMessageAsync(new SendSessionMessageRq
            { InternalSessionId = id, Message = "uno", Kind = "followUp", IdempotencyKey = "q-1" });
        await _business.SendMessageAsync(new SendSessionMessageRq
            { InternalSessionId = id, Message = "dos", Kind = "followUp", IdempotencyKey = "q-2" });
        Assert.Empty(_sender.Messages);

        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
            { InternalSessionId = id, Status = "Idle" });
        Assert.Equal("uno", Assert.Single(_sender.Messages).Message);
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
            { InternalSessionId = id, Status = "Running" });
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
            { InternalSessionId = id, Status = "Idle" });
        Assert.Equal(["uno", "dos"], _sender.Messages.Select(message => message.Message));
    }

    [Fact]
    public async Task UsageSummary_AggregatesTokensAndCostButKeepsLatestContext()
    {
        var id = (await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "usage-start"
        })).Session.InternalSessionId;
        await _business.PublishSessionUsageAsync(new SessionUsageChangedEvent
            { InternalSessionId = id, InputTokens = 10, OutputTokens = 3, CostUsd = 0.1m,
              ContextUsedTokens = 10, ContextWindowTokens = 100, Ts = DateTime.UtcNow });
        await _business.PublishSessionUsageAsync(new SessionUsageChangedEvent
            { InternalSessionId = id, InputTokens = 20, OutputTokens = 7, CostUsd = 0.2m,
              ContextUsedTokens = 30, ContextWindowTokens = 100, Ts = DateTime.UtcNow });

        var usage = await _business.GetSessionUsageAsync(id, 0, 100);
        Assert.Equal(2, usage.History.Count);
        Assert.Equal(30, usage.Summary!.InputTokens);
        Assert.Equal(10, usage.Summary.OutputTokens);
        Assert.Equal(0.3m, usage.Summary.CostUsd);
        Assert.Equal(30, usage.Summary.ContextUsedTokens);
        Assert.Equal(30m, usage.Summary.ContextPercent);
    }

    [Fact]
    public async Task Compact_IsIdempotentAndBlocksConcurrentOperationUntilCompletion()
    {
        var id = (await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "compact-start"
        })).Session.InternalSessionId;
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
            { InternalSessionId = id, Status = "Idle" });
        var first = await _business.CompactSessionAsync(new CompactSessionRq
            { InternalSessionId = id, IdempotencyKey = "compact-1" });
        var replay = await _business.CompactSessionAsync(new CompactSessionRq
            { InternalSessionId = id, IdempotencyKey = "compact-1" });
        Assert.Equal(first.OperationId, replay.OperationId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _business.CompactSessionAsync(
            new CompactSessionRq { InternalSessionId = id, IdempotencyKey = "compact-2" }));
        Assert.Single(_sender.Compactions);

        await _business.PublishSessionCompactionAsync(new SessionCompactionEvent
            { InternalSessionId = id, OperationId = first.OperationId, Status = "completed", Ts = DateTime.UtcNow });
        await _business.CompactSessionAsync(new CompactSessionRq
            { InternalSessionId = id, IdempotencyKey = "compact-2" });
        Assert.Equal(2, _sender.Compactions.Count);
    }

    [Fact]
    public async Task StartSession_WithLlmType_PersistsAndDispatchesModelAndThinking()
    {
        var llmTypeId = await GetLlmTypeIdAsync("github-copilot/claude-sonnet-4.6");
        var result = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId,
            Provider = "pi",
            Repo = @"C:\repo",
            Prompt = "revisa",
            IdempotencyKey = "idem-model",
            LlmTypeID = llmTypeId,
            Thinking = "high"
        });

        Assert.Equal("pi", result.Session.Provider);
        Assert.Equal(llmTypeId, result.Session.LlmTypeID);
        Assert.Equal("high", result.Session.Thinking);
        var command = Assert.Single(_sender.Starts);
        Assert.Equal("github-copilot/claude-sonnet-4.6", command.Model);
        Assert.Equal("high", command.Thinking);
    }

    [Fact]
    public async Task Output_UsesOneGlobalSequenceAcrossUserAndBridge_AndDeduplicatesBoth()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "prompt inicial", IdempotencyKey = "idem-output"
        });
        var id = start.Session.InternalSessionId;

        var firstBridgeEvent = new SessionOutputEvent
        {
            InternalSessionId = id, Seq = 1, Stream = "agent", Chunk = "respuesta 1"
        };
        await _business.OnSessionOutputAsync(firstBridgeEvent);
        await _business.OnSessionOutputAsync(firstBridgeEvent); // replay del bridge

        var send = new SendSessionMessageRq
        {
            InternalSessionId = id, Message = "continua", IdempotencyKey = "idem-message"
        };
        await _business.SendMessageAsync(send);
        await _business.SendMessageAsync(send); // retry: redispatch con misma key; bridge deduplica

        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Seq = 2, Stream = "agent", Chunk = "respuesta 2"
        });

        var output = await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id });
        Assert.NotNull(output.Session);
        Assert.Equal(id, output.Session!.InternalSessionId);
        Assert.Equal([1L, 2L, 3L, 4L], output.Output.Select(item => item.Seq));
        Assert.Equal(["user", "agent", "user", "agent"], output.Output.Select(item => item.Stream));
        Assert.Equal(["prompt inicial", "respuesta 1", "continua", "respuesta 2"],
            output.Output.Select(item => item.Chunk));
        Assert.Equal(2, _sender.MessageCount);
        Assert.All(_sender.Messages, command => Assert.Equal("idem-message", command.IdempotencyKey));
    }

    [Fact]
    public async Task OutputDedup_SurvivesRingBufferPrune()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-prune"
        });
        var id = start.Session.InternalSessionId;
        var database = new AgentSessionDatabase();

        await using var conn = await _fx.Factory.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        Assert.True(await database.AppendOutputAsync(conn, tx, id, "local-log:agent:1",
            "agent", "uno", DateTime.UtcNow, CancellationToken.None));
        Assert.True(await database.AppendOutputAsync(conn, tx, id, "local-log:agent:2",
            "agent", "dos", DateTime.UtcNow, CancellationToken.None));
        await database.PruneOutputAsync(conn, tx, id, keep: 1, ct: CancellationToken.None);

        // La fila local-log:agent:1 ya fue podada, pero su clave sigue en AgentSessionOutputDedup.
        Assert.False(await database.AppendOutputAsync(conn, tx, id, "local-log:agent:1",
            "agent", "uno", DateTime.UtcNow, CancellationToken.None));
        await tx.CommitAsync();

        var rows = await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id });
        Assert.Single(rows.Output);
        Assert.Equal("dos", rows.Output[0].Chunk);
        Assert.Equal(3, rows.LastSeq);
    }

    [Fact]
    public async Task FileChanges_AreOrderedIdempotentSurvivePruneAndCascade()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-files"
        });
        var id = start.Session.InternalSessionId;
        var changes = new[]
        {
            new SessionFileChangePayload { Path = @"C:\repo\src\a.cs", Kind = "update", Diff = "@@ -1 +1 @@\n-a\n+b" },
            new SessionFileChangePayload { Path = @"C:\repo\src\b.cs", Kind = "created", Diff = "@@ -0,0 +1 @@\n+x" }
        };

        await _business.PublishSessionFileChangesAsync(id, "codex:item-1", changes, @"C:\repo");
        await _business.PublishSessionFileChangesAsync(id, "codex:item-1", changes, @"C:\repo");

        var listed = await _business.GetSessionFileChangesAsync(new GetSessionFileChangesRq { InternalSessionId = id });
        Assert.Equal([2L, 3L], listed.Changes.Select(change => change.Seq));
        Assert.Equal(["src/a.cs", "src/b.cs"], listed.Changes.Select(change => change.Path));
        Assert.Equal(["update", "add"], listed.Changes.Select(change => change.Kind));

        var database = new AgentSessionDatabase();
        await using (var conn = await _fx.Factory.OpenAsync())
        await using (var tx = (SqlTransaction)await conn.BeginTransactionAsync())
        {
            Assert.True(await database.AppendOutputAsync(conn, tx, id, "local-log:agent:after-files",
                "agent", "final", DateTime.UtcNow, CancellationToken.None));
            await database.PruneOutputAsync(conn, tx, id, keep: 2, ct: CancellationToken.None);
            await tx.CommitAsync();
        }

        var output = await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id });
        Assert.Equal(["user", "files", "files", "agent"], output.Output.Select(row => row.Stream));
        Assert.Equal(2, (await _business.GetSessionFileChangesAsync(
            new GetSessionFileChangesRq { InternalSessionId = id })).Changes.Count);

        await using var deleteConn = await _fx.Factory.OpenAsync();
        await using (var delete = new SqlCommand("DELETE FROM owl.AgentSession WHERE InternalSessionId = @id;", deleteConn))
        {
            delete.Parameters.AddWithValue("@id", id);
            await delete.ExecuteNonQueryAsync();
        }
        await using var count = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM owl.AgentSessionOutput WHERE InternalSessionId = @id)
                 + (SELECT COUNT(*) FROM owl.AgentSessionOutputDedup WHERE InternalSessionId = @id);
            """, deleteConn);
        count.Parameters.AddWithValue("@id", id);
        Assert.Equal(0, Convert.ToInt32(await count.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Output_UnknownSession_ReturnsNullableSessionWithoutListingAllSessions()
    {
        var output = await _business.GetSessionOutputAsync(new GetSessionOutputRq
        {
            InternalSessionId = "missing-session"
        });

        Assert.Null(output.Session);
        Assert.Empty(output.Output);
        Assert.Equal(0, output.LastSeq);
    }

    [Fact]
    public async Task Output_PartRowsConcatenateIntoOneMessage_AndSealAddsOnlySuffix()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-parts"
        });
        var id = start.Session.InternalSessionId;
        const string messageId = "msg-1";

        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Stream = "agent", Chunk = "Hel", MessageId = messageId,
            Phase = "part", SourceEventId = "t:s:msg-1:p1"
        });
        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Stream = "agent", Chunk = "lo ", MessageId = messageId,
            Phase = "part", SourceEventId = "t:s:msg-1:p2"
        });
        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Stream = "agent", Chunk = "world", MessageId = messageId,
            Phase = "final", SourceEventId = "t:s:msg-1:final"
        });

        var rows = (await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id }))
            .Output.Where(r => r.MessageId == messageId).OrderBy(r => r.Seq).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(["part", "part", "final"], rows.Select(r => r.Phase));
        Assert.Equal("Hello world", string.Concat(rows.Select(r => r.Chunk)));
    }

    // Regresion 2026-08-31: los MessageId de herramienta de grok (grok:{sesion}:{prompt}:tool:{id})
    // pasaban de 120 caracteres y el INSERT moria con "String or binary data would be truncated",
    // dejando la sesion muda. La columna es ahora NVARCHAR(200) (mig. 101) y por encima de ese
    // ancho el id degrada a hash estable en vez de abortar la fila.
    [Fact]
    public async Task Output_LongMessageId_IsPersistedAndCappedInsteadOfTruncating()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-longmsg"
        });
        var id = start.Session.InternalSessionId;
        // Forma real que fallaba: 123 caracteres, ahora dentro del ancho de columna.
        const string grokToolMessageId =
            "grok:01a0591d-35be-70c2-a088-19bf40bcd620:bba5790c5b844e8da88959be5fbbcbc6:tool:" +
            "call-bc6ea016-3d77-4616-817d-a79d4d7f32e8-0";
        var overflowMessageId = "grok:" + new string('x', 400);

        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Stream = "tool", Chunk = "", MessageId = grokToolMessageId,
            Phase = "final", SourceEventId = "grok:s:tool:1:final", Title = "leer fichero"
        });
        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Stream = "tool", Chunk = "", MessageId = overflowMessageId,
            Phase = "final", SourceEventId = "grok:s:tool:2:final", Title = "id imposible"
        });

        var rows = (await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id }))
            .Output.Where(r => r.Stream == "tool").OrderBy(r => r.Seq).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(grokToolMessageId, rows[0].MessageId);
        Assert.StartsWith("msg:", rows[1].MessageId);
        Assert.All(rows, row => Assert.True(row.MessageId!.Length <= 200));
    }

    [Fact]
    public async Task Output_LongTitle_IsPersistedWithoutTruncation()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-longtitle"
        });
        var id = start.Session.InternalSessionId;
        var title = "pwsh -Command " + new string('x', 5000);

        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Stream = "tool", Chunk = "", MessageId = "tool-long-title",
            Phase = "final", SourceEventId = "grok:s:tool:title:final", Title = title
        });

        var row = Assert.Single((await _business.GetSessionOutputAsync(new GetSessionOutputRq
        {
            InternalSessionId = id
        })).Output, output => output.MessageId == "tool-long-title");
        Assert.Equal(title, row.Title);
    }

    [Fact]
    public async Task Output_PartReplay_IsIdempotentPerOrdinal()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-replay"
        });
        var id = start.Session.InternalSessionId;
        var evt = new SessionOutputEvent
        {
            InternalSessionId = id, Stream = "agent", Chunk = "x", MessageId = "m1",
            Phase = "part", SourceEventId = "t:s:m1:p1"
        };
        await _business.OnSessionOutputAsync(evt);
        await _business.OnSessionOutputAsync(evt);

        var rows = (await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id }))
            .Output.Where(r => r.MessageId == "m1").ToList();
        Assert.Single(rows);
        Assert.Equal("x", rows[0].Chunk);
    }

    [Fact]
    public async Task Prune_KeepsNewestMessages_NotNewestRows()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-prune-msg"
        });
        var id = start.Session.InternalSessionId;
        var database = new AgentSessionDatabase();

        await using var conn = await _fx.Factory.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        // Mensaje antiguo con 3 parts; mensaje nuevo con 1 part.
        foreach (var (src, mid, chunk) in new[]
                 {
                     ("old:p1", "old-msg", "a"), ("old:p2", "old-msg", "b"), ("old:p3", "old-msg", "c"),
                     ("new:p1", "new-msg", "z")
                 })
        {
            Assert.True(await database.AppendOutputAsync(conn, tx, id, src, "agent", chunk, DateTime.UtcNow,
                CancellationToken.None, messageId: mid, phase: "part"));
        }
        // keep=1: solo el mensaje mas reciente (new-msg). Las 3 parts de old-msg se podan juntas
        // aunque sumen mas filas que new-msg. El user:start es un mensaje mas antiguo.
        await database.PruneOutputAsync(conn, tx, id, keep: 1, ct: CancellationToken.None);
        await tx.CommitAsync();

        var rows = (await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id })).Output
            .Where(r => r.Stream != "user").ToList();
        Assert.DoesNotContain(rows, r => r.MessageId == "old-msg");
        Assert.Single(rows);
        Assert.Equal("new-msg", rows[0].MessageId);
        Assert.Equal("z", rows[0].Chunk);
    }

    [Fact]
    public async Task Output_LegacyRowWithoutMessageId_DefaultsToFinalPhase()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "inicio", IdempotencyKey = "idem-legacy"
        });
        var id = start.Session.InternalSessionId;

        await _business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = id, Seq = 1, Stream = "agent", Chunk = "legacy",
            SourceEventId = "bridge-legacy-1"
        });

        var row = (await _business.GetSessionOutputAsync(new GetSessionOutputRq { InternalSessionId = id }))
            .Output.Single(r => r.Chunk == "legacy");
        Assert.Null(row.MessageId);
        Assert.Equal("final", row.Phase);
    }

    [Fact]
    public async Task OnSessionStatusChanged_TransitionsToTerminal_SetsEndedAtAndNotifiesOnce()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "trabajo", IdempotencyKey = "idem-flow"
        });
        var id = start.Session.InternalSessionId;

        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent { InternalSessionId = id, Status = "Running" });
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent { InternalSessionId = id, Status = "Completed" });
        // Repeticion del mismo estado: NO es transicion real, no debe volver a notificar.
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent { InternalSessionId = id, Status = "Completed" });

        var (status, endedAtNull) = await ReadStatusAsync(id);
        Assert.Equal((int)SessionStatus.Completed, status);
        Assert.False(endedAtNull); // EndedAt fijado al llegar a terminal

        // Queued->Running y Running->Completed = 2 notificaciones; el Completed->Completed no cuenta.
        Assert.Equal(2, _observer.StatusNotifications.Count);
        Assert.All(_observer.StatusNotifications, n => Assert.Equal(id, n.SessionId));
    }

    [Fact]
    public async Task SendMessage_ToTerminalSessionWithoutExternalId_Throws()
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "x", IdempotencyKey = "idem-term"
        });
        var id = start.Session.InternalSessionId;
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent { InternalSessionId = id, Status = "Completed" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _business.SendMessageAsync(new SendSessionMessageRq { InternalSessionId = id, Message = "hola" }));
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Stopped")]
    [InlineData("Failed")]
    public async Task SendMessage_ToResumableSession_Dispatches(string terminalStatus)
    {
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "x", IdempotencyKey = $"idem-resume-{terminalStatus}"
        });
        var id = start.Session.InternalSessionId;
        await _business.OnSessionStartedAsync(new SessionStartedEvent
        {
            InternalSessionId = id, ExternalSessionId = $"external-{id}", StartedAt = DateTime.UtcNow
        });
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
        {
            InternalSessionId = id, Status = terminalStatus
        });

        await _business.SendMessageAsync(new SendSessionMessageRq
        {
            InternalSessionId = id, Message = "continua", IdempotencyKey = $"resume-{terminalStatus}"
        });

        var sent = Assert.Single(_sender.Messages);
        Assert.Equal(id, sent.InternalSessionId);
        Assert.Equal("continua", sent.Message);
        Assert.Equal("turn", sent.Kind);
        var after = await ReadStatusAsync(id);
        Assert.Equal((int)SessionStatus.Starting, after.Status);
        Assert.True(after.EndedAtNull); // prior Stopped/Failed/Completed timestamp cleared.
    }

    [Theory]
    [InlineData("Stopped")]
    [InlineData("Completed")]
    [InlineData("Failed")]
    public async Task ExplicitTurnResumesTerminalSessionInPlaceWithoutCreatingAnother(string status)
    {
        var key = $"idem-explicit-resume-{status}";
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "original prompt", IdempotencyKey = key
        });
        var id = start.Session.InternalSessionId;
        await _business.OnSessionStartedAsync(new SessionStartedEvent
        {
            InternalSessionId = id, ExternalSessionId = $"native-{id}", StartedAt = DateTime.UtcNow
        });
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
        {
            InternalSessionId = id, Status = status
        });
        await _business.SendMessageAsync(new SendSessionMessageRq
        {
            InternalSessionId = id, Message = "resume with this instruction", Kind = "turn",
            IdempotencyKey = $"resume-message-{status}"
        });
        var command = Assert.Single(_sender.Messages);
        Assert.Equal(id, command.InternalSessionId);
        Assert.Equal("turn", command.Kind);
        Assert.Equal((int)SessionStatus.Starting, (await ReadStatusAsync(id)).Status);
        Assert.True((await ReadStatusAsync(id)).EndedAtNull);
        Assert.Equal(1, await CountSessionsByIdemAsync(key));
        await using var conn = await _fx.Factory.OpenAsync();
        await using var query = new SqlCommand(
            "SELECT ExternalSessionId FROM owl.AgentSession WHERE InternalSessionId=@id", conn);
        query.Parameters.AddWithValue("@id", id);
        Assert.Equal($"native-{id}", await query.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("Stopped", "followUp")]
    [InlineData("Stopped", "steer")]
    [InlineData("Completed", "followUp")]
    [InlineData("Failed", "steer")]
    public async Task TerminalSessionMapsLegacyFollowUpOrSteerIntoNewTurn(
        string previousStatus, string requestedKind)
    {
        var key = $"legacy-resume-{previousStatus}-{requestedKind}";
        var start = await _business.StartSessionAsync(new StartSessionRq
        {
            MachineId = MachineId, Repo = @"C:\repo", Prompt = "original",
            IdempotencyKey = key
        });
        var id = start.Session.InternalSessionId;
        await _business.OnSessionStartedAsync(new SessionStartedEvent
        {
            InternalSessionId = id, ExternalSessionId = $"native-{id}"
        });
        await _business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
        {
            InternalSessionId = id, Status = previousStatus
        });

        await _business.SendMessageAsync(new SendSessionMessageRq
        {
            InternalSessionId = id, Message = "continue from existing history",
            Kind = requestedKind, IdempotencyKey = $"new-turn-{key}"
        });

        var sent = Assert.Single(_sender.Messages);
        Assert.Equal(id, sent.InternalSessionId);
        Assert.Equal("turn", sent.Kind);
        Assert.Equal("continue from existing history", sent.Message);
        Assert.Equal((int)SessionStatus.Starting, (await ReadStatusAsync(id)).Status);
        Assert.True((await ReadStatusAsync(id)).EndedAtNull);
        Assert.Equal(1, await CountSessionsByIdemAsync(key));
        await using var conn = await _fx.Factory.OpenAsync();
        await using var query = new SqlCommand(
            "SELECT ExternalSessionId FROM owl.AgentSession WHERE InternalSessionId=@id", conn);
        query.Parameters.AddWithValue("@id", id);
        Assert.Equal($"native-{id}", await query.ExecuteScalarAsync());
    }
    private async Task<int> CountSessionsByIdemAsync(string key)
    {
        await using var conn = await _fx.Factory.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM owl.AgentSession WHERE IdempotencyKey = @k;", conn);
        cmd.Parameters.AddWithValue("@k", key);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private async Task<int> GetLlmTypeIdAsync(string modelId)
    {
        await using var conn = await _fx.Factory.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT LlmTypeID FROM owl.LlmType WHERE ModelId = @model;", conn);
        cmd.Parameters.AddWithValue("@model", modelId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private async Task<(int Status, bool EndedAtNull)> ReadStatusAsync(string internalId)
    {
        await using var conn = await _fx.Factory.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT Status, CASE WHEN EndedAt IS NULL THEN 1 ELSE 0 END FROM owl.AgentSession WHERE InternalSessionId = @id;", conn);
        cmd.Parameters.AddWithValue("@id", internalId);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetInt32(0), r.GetInt32(1) == 1);
    }

    private static void ResetAgentTables(IntegrationDatabaseFixture fx)
    {
        using var conn = new SqlConnection(fx.ConnectionString);
        conn.Open();
        // AgentSessionOutput cae por cascada al borrar AgentSession.
        using var cmd = new SqlCommand("""
            DELETE FROM owl.AgentSessionAttachment;
            DELETE FROM owl.AgentSessionInputQueue;
            DELETE FROM owl.AgentSessionCompaction;
            DELETE FROM owl.AgentSessionUsage;
            DELETE FROM owl.AgentSession;
            DELETE FROM owl.AgentMachine;
            """, conn);
        cmd.ExecuteNonQuery();
    }

    private static void SeedMachine(IntegrationDatabaseFixture fx)
    {
        using var conn = new SqlConnection(fx.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand("""
            INSERT INTO owl.AgentMachine (MachineId, OwnerUserId, DisplayName, TokenHash, IsOnline)
            VALUES (@id, N'owl', @id, N'x', 1);
            """, conn);
        cmd.Parameters.AddWithValue("@id", MachineId);
        cmd.ExecuteNonQuery();
    }

    // ---- fakes ----

    private sealed class FakeSender : IAgentCommandSender
    {
        public readonly HashSet<string> Online = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<StartSessionCommand> Starts = [];
        public readonly List<SendMessageCommand> Messages = [];
        public readonly List<CompactSessionCommand> Compactions = [];
        public int StartCount => Starts.Count;
        public int MessageCount => Messages.Count;

        public bool IsMachineOnline(string machineId) => Online.Contains(machineId);
        public Task SendStartAsync(string machineId, StartSessionCommand command, CancellationToken ct = default)
        {
            Starts.Add(command);
            return Task.CompletedTask;
        }
        public Task SendMessageAsync(string machineId, SendMessageCommand command, CancellationToken ct = default)
        {
            Messages.Add(command);
            return Task.CompletedTask;
        }
        public Task SendStopAsync(string machineId, StopSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendCompactAsync(string machineId, CompactSessionCommand command, CancellationToken ct = default)
        {
            Compactions.Add(command);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSessionObserver : IAgentSessionObserver
    {
        public readonly List<(string MachineId, string SessionId, string Status)> StatusNotifications = new();

        public Task OnStatusChangedAsync(AgentSessionData session, SessionStatus previous, string? reason,
            CancellationToken ct = default)
        {
            StatusNotifications.Add((session.MachineId, session.InternalSessionId, session.Status.ToString()));
            return Task.CompletedTask;
        }
    }
}
