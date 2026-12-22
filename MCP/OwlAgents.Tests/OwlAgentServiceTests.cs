using OwlAgents.Core.Configuration;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;

namespace OwlAgents.Tests;

// Lo que decide owl antes y despues de llamar a la API: resolver proveedor, modelo y thinking,
// validar el destino y saber cuando ha terminado un turno. Ninguna prueba abre red ni arranca un CLI.
public sealed class OwlAgentServiceTests
{
    private const string Providers = "api/v1/agents/providers";
    private const string Models = "api/v1/agents/llmtypes";
    private const string Start = "api/v1/agents/sessions/start";
    private const string Output = "api/v1/agents/sessions/output";
    private const string Send = "api/v1/agents/sessions/send";
    private const string Sessions = "api/v1/agents/sessions/search";
    private const string Stop = "api/v1/agents/sessions/stop";
    private const string Machines = "api/v1/agents/machines";
    private const string Configs = "api/agents/configs/search";
    private const string ConfigPrompts = "api/agents/configs/prompts/search";
    private const string SessionConfigs = "api/v1/agents/session-configs/search";
    private const string Prompts = "api/v1/agents/prompts/search";

    [Fact]
    public async Task GroupHierarchyIsForwardedInStartContract()
    {
        var api = Catalog().Enqueue(Start, new StartSessionRs(Session())).StartConfirmed();
        await new OwlAgentService(Options(), api).StartAsync(Request() with
        {
            AgentsGroupId = 17, ParentInternalSessionId = "parent-session",
            Role = "reviewer", Capabilities = ["csharp", "testing"]
        });
        var request = Assert.Single(api.BodiesOf<StartSessionRq>(Start));
        Assert.Equal(17, request.AgentsGroupID);
        Assert.Equal("parent-session", request.ParentInternalSessionId);
        Assert.Equal("reviewer", request.AgentRole);
        Assert.Equal(["csharp", "testing"], request.AgentCapabilities);
    }

    [Fact]
    public async Task PeerMessageRequiresSenderCredentialBeforeAnyBackendCall()
    {
        var api = new FakeOwlApiClient();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new OwlAgentService(Options(), api).SendAsync(new AgentSendRequest
            {
                InternalSessionId = "s1", SenderSessionId = "s2", Message = "test"
            }));
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task IdentifiedPeerMessagesGoToAuthenticatedBackendNotLegacySend()
    {
        const string peerPath = "api/v1/agents/sessions/agent-message";
        var api = new FakeOwlApiClient()
            .Enqueue(Output, new GetSessionOutputRs([], 4, null,
                Session(AgentSessionStatus.Idle) with { LastSeq = 4 }))
            .Enqueue(peerPath, new SendAgentMessageRs(
                MessageId: "m1", RecipientInternalSessionId: "s1",
                SenderInternalSessionId: "s2", AgentsGroupID: 17,
                Delivery: "turn", RecipientLastSeq: 8, RecipientBeforeSeq: 4));
        var result = await new OwlAgentService(Options(), api).SendAsync(new AgentSendRequest
        {
            InternalSessionId = "s1", SenderSessionId = "s2",
            SenderToken = "session-bound-token", Message = "review this"
        });
        var request = Assert.Single(api.BodiesOf<SendAgentMessageRq>(peerPath));
        Assert.Equal("s2", request.SenderInternalSessionId);
        Assert.Equal("session-bound-token", request.SenderToken);
        Assert.Equal("m1", result.AgentMessage?.MessageId);
        Assert.Equal(4, result.LastSeq);
        Assert.Empty(api.BodiesOf<SendSessionMessageRq>(Send));
    }

    [Fact]
    public async Task ReplyHandleWithoutRecipientIdKeepsPreDeliveryCursor()
    {
        const string peerPath = "api/v1/agents/sessions/agent-message";
        var api = new FakeOwlApiClient()
            .Enqueue(peerPath, new SendAgentMessageRs(
                RecipientInternalSessionId: "replied-parent",
                SenderInternalSessionId: "child",
                RecipientBeforeSeq: 12, RecipientLastSeq: 20, Delivery: "turn"));
        var result = await new OwlAgentService(Options(), api).SendIdentifiedAsync(new AgentSendRequest
        {
            InternalSessionId = "", SenderSessionId = "child", SenderToken = "credential",
            ReplyHandle = "signed-reply-handle", Message = "reply"
        });

        Assert.Equal("replied-parent", result.InternalSessionId);
        Assert.Equal(12, result.LastSeq);
        var request = Assert.Single(api.BodiesOf<SendAgentMessageRq>(peerPath));
        Assert.Null(request.InternalSessionId);
        Assert.Equal("signed-reply-handle", request.ReplyHandle);
        Assert.Empty(api.BodiesOf<SendSessionMessageRq>(Send));
    }

    [Fact]
    public async Task GroupContextForCoordinatorDoesNotRequireFakeSessionIdentity()
    {
        const string path = "api/v1/agents/groups/context";
        var api = new FakeOwlApiClient().Enqueue(path, new GetAgentGroupContextRs(
            Group: new AgentsGroupData(17, "owner", "team"), RosterTotal: 2));
        var result = await new OwlAgentService(Options(), api)
            .GetGroupContextAsync(null, null, 17, true, 50, CancellationToken.None);
        var request = Assert.Single(api.BodiesOf<GetAgentGroupContextRq>(path));
        Assert.Null(request.InternalSessionId);
        Assert.Equal(17, request.AgentsGroupID);
        Assert.Equal(2, result.RosterTotal);
    }

    [Fact]
    public async Task MissingGroupContextScopeIsRejectedLocally()
    {
        var api = new FakeOwlApiClient();
        await Assert.ThrowsAsync<ArgumentException>(() => new OwlAgentService(Options(), api)
            .GetGroupContextAsync(null, null, null, true, 100, CancellationToken.None));
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task TheAgentNameTravelsAsProviderAndLlmTypeId()
    {
        var api = Catalog().Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();
        var service = new OwlAgentService(Options(), api);

        await service.StartAsync(Request());

        var body = Assert.Single(api.BodiesOf<StartSessionRq>(Start));
        Assert.Equal(169, body.LlmTypeID);
        Assert.Equal("grok", body.Provider);
        Assert.Equal("high", body.Thinking);
        Assert.Equal(@"C:\repo", body.Repo);
        // Sin clave explicita owl genera una: repetir el mismo comando no debe arrancar dos agentes.
        Assert.False(string.IsNullOrWhiteSpace(body.IdempotencyKey));
    }

    [Fact]
    public async Task TheAgentCanAlsoBeTheAgentConfigId()
    {
        var api = Catalog().Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();
        var service = new OwlAgentService(Options(), api);

        await service.StartAsync(Request() with { Agent = "2" });

        Assert.Equal(169, Assert.Single(api.BodiesOf<StartSessionRq>(Start)).LlmTypeID);
    }

    // El arranque solo necesita las configuraciones: pedir proveedores o modelos seria una llamada
    // de mas por sesion, y en un pool de 16 miembros, dieciseis.
    [Fact]
    public async Task StartingDoesNotAskForTheProviderOrModelCatalog()
    {
        var api = Catalog().Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request());

        Assert.DoesNotContain(api.Calls, call =>
            call.Path.Contains("llmtypes", StringComparison.Ordinal) ||
            call.Path.Contains("providers", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnknownAgentListsTheStoredConfigurations()
    {
        var service = new OwlAgentService(Options(), Catalog());

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => service.StartAsync(Request() with { Agent = "terra" }));

        Assert.Contains("Unknown agent 'terra'", exception.Message);
        Assert.Contains("demo-translations (#2)", exception.Message);
    }

    // La configuracion existe pero su modelo no: el fallo tiene que senalar la configuracion rota,
    // no invitar a elegir otro modelo, que es justo lo que este cambio elimina.
    [Fact]
    public async Task AnAgentWhoseModelIsMissingFromTheCatalogIsRefusedInsteadOfGuessed()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Configs, new GetAgentConfigsRs(
                [Config() with { ProviderKey = "", ModelId = null, ThinkingOptions = null }]));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new OwlAgentService(Options(), api).StartAsync(Request()));

        Assert.Contains("not in the owl.LlmType catalog", exception.Message);
        Assert.Empty(api.BodiesOf<StartSessionRq>(Start));
    }

    // owl.Agent.Name no es unico: con dos homonimos, el AgentConfigID es la unica forma de nombrar
    // uno concreto, asi que la ambiguedad se rechaza en vez de elegir por el llamador.
    [Fact]
    public async Task AnAmbiguousAgentNameIsRejectedInsteadOfGuessed()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Configs, new GetAgentConfigsRs(
            [
                Config(),
                Config() with
                {
                    AgentConfigID = 3, LlmTypeID = 167, ModelId = "xai/grok-4.6", ProviderKey = "pi"
                }
            ]));

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), api).StartAsync(Request()));

        Assert.Contains("ambiguous", exception.Message);
        Assert.Contains("#2", exception.Message);
        Assert.Contains("#3", exception.Message);
        Assert.Contains("agentConfigID", exception.Message);
    }

    [Fact]
    public async Task ThinkingIsCheckedAgainstTheLevelsOfTheModel()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), Catalog()).StartAsync(
                Request() with { Thinking = "xhigh" }));

        Assert.Contains("low, medium, high", exception.Message);
    }

    // Sin thinking explicito y sin thinking del agente, se arranca en high: el nivel deja de poder
    // quedarse sin decidir, que era el agujero de "--thinking needs --model".
    [Fact]
    public async Task ThinkingDefaultsToHighWhenTheAgentDoesNotSetOne()
    {
        var api = Catalog().Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request() with { Thinking = null });

        Assert.Equal("high", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).Thinking);
    }

    [Fact]
    public async Task TheAgentDefaultThinkingWinsOverTheHighFallback()
    {
        var api = Catalog(defaultThinking: "low").Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request() with { Thinking = null });

        Assert.Equal("low", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).Thinking);
    }

    [Fact]
    public async Task ExplicitThinkingWinsOverTheAgentDefault()
    {
        var api = Catalog(defaultThinking: "low").Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request() with { Thinking = "medium" });

        Assert.Equal("medium", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).Thinking);
    }

    // Un default malo guardado en el agente no puede degradarse a otro nivel en silencio, y el error
    // tiene que decir que ese nivel no lo escribio quien llama.
    [Fact]
    public async Task AnAgentDefaultThinkingTheModelRejectsFailsInsteadOfFallingBack()
    {
        var api = Catalog(defaultThinking: "xhigh");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), api).StartAsync(Request() with { Thinking = null }));

        Assert.Contains("low, medium, high", exception.Message);
        Assert.Contains("agent", exception.Message);
        Assert.Contains("default", exception.Message);
        Assert.Empty(api.BodiesOf<StartSessionRq>(Start));
    }

    // Modelo sin niveles declarados: no hay nada contra lo que validar y decide el backend.
    [Fact]
    public async Task AModelWithoutDeclaredLevelsLetsTheBackendDecide()
    {
        var api = Catalog(thinkingOptions: null).Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request() with { Thinking = null });

        Assert.Equal("high", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).Thinking);
    }

    // ResolveProvider sigue viva donde importa: el listado de modelos de un proveedor.
    [Fact]
    public async Task ListingModelsStillRejectsAnUnknownProvider()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Providers, new GetAgentProvidersRs([new AgentProviderTypeData(4, "grok", "grok")]));

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), api).GetModelsAsync("gronk", CancellationToken.None));

        Assert.Contains("Unknown provider 'gronk'", exception.Message);
        Assert.Contains("grok", exception.Message);
    }

    // Con dos maquinas vivas, la de este PC gana sin que nadie tenga que buscar su nombre.
    [Fact]
    public async Task TheLocalHostDecidesTheMachineWhenSeveralAreRegistered()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Machines, new GetMachinesRs([Machine("OTRO"), Machine("PRIMARY")]))
            .Enqueue(Configs, new GetAgentConfigsRs([Config()]))
            .Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api, new FakeHostIdentity("primary"))
            .StartAsync(Request());

        Assert.Equal("PRIMARY", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).MachineId);
    }

    [Fact]
    public async Task AnExplicitMachineStillWinsOverTheLocalHost()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Configs, new GetAgentConfigsRs([Config()]))
            .Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api, new FakeHostIdentity("PRIMARY"))
            .StartAsync(Request() with { MachineId = "OTRO" });

        Assert.Equal("OTRO", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).MachineId);
    }

    [Fact]
    public async Task MachinesReportTheHostAndWhichRowIsThisPc()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Machines, new GetMachinesRs([Machine("OTRO"), Machine("PRIMARY")]));

        var result = await new OwlAgentService(Options(), api, new FakeHostIdentity("PRIMARY"))
            .GetMachinesAsync(CancellationToken.None);

        Assert.Equal("PRIMARY", result.LocalMachineId);
        Assert.Equal("PRIMARY", result.Host?.MachineName);
        Assert.Equal("primary", result.Host?.UserName);
    }

    [Fact]
    public async Task WorkspaceAndRawPathAreTwoWaysOfSayingTheSameThingSoOnlyOneIsAccepted()
    {
        var service = new OwlAgentService(Options(), Catalog());

        var both = await Assert.ThrowsAsync<ArgumentException>(
            () => service.StartAsync(Request() with
            {
                Destination = new AgentDestination(WorkspaceId: "repos", Repo: @"C:\repo")
            }));
        Assert.Contains("only one", both.Message);

        var neither = await Assert.ThrowsAsync<ArgumentException>(
            () => service.StartAsync(Request() with { Destination = new AgentDestination() }));
        Assert.Contains("needs a destination", neither.Message);
    }

    [Fact]
    public async Task AWorkspaceDestinationTravelsAsWorkspaceAndRelativePath()
    {
        var api = Catalog().Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request() with
        {
            Destination = new AgentDestination(WorkspaceId: "repos", RelativePath: "DEMO/CommonCore")
        });

        var body = Assert.Single(api.BodiesOf<StartSessionRq>(Start));
        Assert.Equal("repos", body.WorkspaceId);
        Assert.Equal("DEMO/CommonCore", body.RelativePath);
        Assert.Equal("", body.Repo);
    }

    // El arranque devolvia la fila Queued que persiste la API, y quien delegaba la leia como "no ha
    // arrancado" aunque el agente estuviera arrancando: se daban por fallidas delegaciones buenas.
    [Fact]
    public async Task StartWaitsForTheRuntimeToConfirmTheSessionLeftTheQueue()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(Output,
                new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Starting)),
                new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Running)));

        var result = await new OwlAgentService(Options(), api).StartAsync(Request());

        Assert.Equal(AgentSessionStatus.Running, result.Session.Status);
        Assert.True(result.Running);
        Assert.False(result.StartTimedOut);
        // Confirmar el arranque no es esperar el turno: eso sigue siendo cosa de wait.
        Assert.False(result.Waited);
    }

    // Un arranque lento no es un arranque fallido: el handle vale igual y la espera sigue sirviendo.
    [Fact]
    public async Task AStartStillQueuedAfterTheConfirmationWindowIsReportedNotFailed()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(Output, new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Queued)));

        var result = await new OwlAgentService(
            Options() with { AgentStartConfirmation = TimeSpan.FromMilliseconds(30) },
            api).StartAsync(Request());

        Assert.Equal("s1", result.Session.InternalSessionId);
        Assert.False(result.Running);
        Assert.True(result.StartTimedOut);
    }

    // Una sesion que muere al arrancar sale del estado de cola pero NO esta corriendo: decir que si
    // lo esta seria exactamente el falso positivo contrario al que arregla la confirmacion.
    [Fact]
    public async Task AFailedStartIsConfirmedAsNotRunning()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(Output, new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Failed)));

        var result = await new OwlAgentService(Options(), api).StartAsync(Request());

        Assert.Equal(AgentSessionStatus.Failed, result.Session.Status);
        Assert.False(result.Running);
        Assert.False(result.StartTimedOut);
    }

    // 181 sesiones no caben en la respuesta de un cliente MCP: el listado se recorta y lo dice.
    [Fact]
    public async Task TheSessionListIsCappedToTheMostRecentAndSaysHowManyThereAre()
    {
        var older = Session(AgentSessionStatus.Idle) with
        {
            InternalSessionId = "old", CreatedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var newer = Session(AgentSessionStatus.Running) with
        {
            InternalSessionId = "new", CreatedAt = new DateTime(2026, 9, 16, 0, 0, 0, DateTimeKind.Utc)
        };
        var api = new FakeOwlApiClient().Enqueue(Sessions, new GetSessionsRs([older, newer]));

        var result = await new OwlAgentService(Options(), api).GetSessionsAsync(
            includeCompleted: false, machineId: null, CancellationToken.None, limit: 1);

        Assert.Equal("new", Assert.Single(result.Sessions).InternalSessionId);
        Assert.Equal(1, result.Count);
        Assert.Equal(2, result.Total);
        Assert.True(result.Truncated);
    }

    // Sin tope no se recorta nada, y el arranque depende de eso para resolver idempotencia contra el
    // catalogo entero.
    [Fact]
    public async Task WithoutALimitTheWholeSessionCatalogComesBack()
    {
        var api = new FakeOwlApiClient().Enqueue(Sessions, new GetSessionsRs(
            [Session(AgentSessionStatus.Idle), Session(AgentSessionStatus.Running)]));

        var result = await new OwlAgentService(Options(), api).GetSessionsAsync(
            includeCompleted: true, machineId: null, CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Equal(2, result.Total);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task PagedWorkspaceSearchPassesFiltersAndUsesBackendTotal()
    {
        var sample = Session(AgentSessionStatus.Completed) with
        {
            InternalSessionId = "page-2", WorkspaceId = "owl"
        };
        var api = new FakeOwlApiClient().Enqueue(Sessions,
            new GetSessionsRs([sample], Total: 42));
        var result = await new OwlAgentService(Options(), api).GetSessionsAsync(
            includeCompleted: true, machineId: null, CancellationToken.None,
            limit: 1, workspaceId: "owl", offset: 10);

        var request = Assert.Single(api.BodiesOf<GetSessionsRq>(Sessions));
        Assert.Equal("owl", request.WorkspaceId);
        Assert.Equal(10, request.Offset);
        Assert.False(request.IncludeContent);
        Assert.Equal(1, request.Limit);
        Assert.True(request.IncludeCompleted);
        Assert.Equal("page-2", Assert.Single(result.Sessions).InternalSessionId);
        Assert.Equal(42, result.Total);
        Assert.Equal(10, result.Offset);
        Assert.Equal(11, result.NextOffset);
        Assert.True(result.HasMore);
    }

    [Fact]
    public async Task UnassignedPageWithNoRowsStillReportsFilteredTotal()
    {
        var api = new FakeOwlApiClient().Enqueue(Sessions,
            new GetSessionsRs([], Total: 2));
        var result = await new OwlAgentService(Options(), api).GetSessionsAsync(
            includeCompleted: true, machineId: null, CancellationToken.None,
            limit: 20, offset: 20, onlyUnassigned: true);

        var request = Assert.Single(api.BodiesOf<GetSessionsRq>(Sessions));
        Assert.True(request.OnlyUnassigned);
        Assert.Null(request.WorkspaceId);
        Assert.Equal(2, result.Total);
        Assert.Equal(0, result.Count);
        Assert.False(result.HasMore);
        Assert.Null(result.NextOffset);
    }

    [Fact]
    public async Task SessionSearchPassesExactAgentsGroupFilter()
    {
        var api = new FakeOwlApiClient().Enqueue(Sessions, new GetSessionsRs([], Total: 0));
        var service = new OwlAgentService(Options(), api);

        var result = await service.GetSessionsAsync(
            includeCompleted: true, machineId: null, CancellationToken.None,
            limit: 25, agentsGroupId: 17);

        Assert.Equal(17, Assert.Single(api.BodiesOf<GetSessionsRq>(Sessions)).AgentsGroupID);
        Assert.Empty(result.Sessions);
    }

    [Fact]
    public async Task SessionSearchRejectsIncompatibleWorkspaceFilters()
    {
        var api = new FakeOwlApiClient();
        await Assert.ThrowsAsync<ArgumentException>(() => new OwlAgentService(Options(), api).GetSessionsAsync(
            includeCompleted: true, machineId: null, CancellationToken.None,
            limit: 5, workspaceId: "owl", onlyUnassigned: true));
        Assert.Empty(api.Calls);
    }
    [Fact]
    public async Task RepeatedIdempotencyKeyReturnsTheOriginalSessionBeforeStartingAnything()
    {
        var original = Session(AgentSessionStatus.Idle) with
        {
            InternalSessionId = "original",
            IdempotencyKey = "same-request",
            LastSeq = 9
        };
        var api = new FakeOwlApiClient().Enqueue(Sessions, new GetSessionsRs([original]));

        var result = await new OwlAgentService(Options(), api).StartAsync(
            Request() with
            {
                IdempotencyKey = "same-request",
                TaskId = "T-13",
                OnConflict = "replace"
            });

        Assert.Equal("original", result.Session.InternalSessionId);
        Assert.Equal(9, result.Session.LastSeq); // Session checkpoint still reflects its actual output.
        Assert.Equal(0, result.LastSeq); // Retry observes the original turn from its safe anchor.
        Assert.Empty(api.BodiesOf<StartSessionRq>(Start));
    }

    [Fact]
    public async Task TaskConflictRejectsByDefaultWithoutCreatingASecondSession()
    {
        var existing = TaskSession("task-1", AgentSessionStatus.Idle);
        var api = new FakeOwlApiClient().Enqueue(Sessions, new GetSessionsRs([existing]));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new OwlAgentService(Options(), api).StartAsync(Request() with { TaskId = "T-13" }));

        Assert.Contains("task-1 (Idle)", exception.Message);
        Assert.Contains("onConflict=resume", exception.Message);
        Assert.Empty(api.BodiesOf<StartSessionRq>(Start));
    }

    [Fact]
    public async Task TaskConflictCanResumeTheExistingSession()
    {
        var existing = TaskSession("task-1", AgentSessionStatus.Completed) with { LastSeq = 12 };
        var api = new FakeOwlApiClient().Enqueue(Sessions, new GetSessionsRs([existing]));

        var result = await new OwlAgentService(Options(), api).StartAsync(Request() with
        {
            TaskId = "T-13",
            OnConflict = "resume"
        });

        Assert.Equal("task-1", result.Session.InternalSessionId);
        Assert.Equal(12, result.LastSeq);
        Assert.Empty(api.BodiesOf<StartSessionRq>(Start));
    }

    [Fact]
    public async Task TaskConflictResumeAlsoReusesStoppedConversationWithNativeHandle()
    {
        var existing = TaskSession("stopped-task-1", AgentSessionStatus.Stopped) with
        {
            ExternalSessionId = "native-thread-one", LastSeq = 31
        };
        var api = new FakeOwlApiClient().Enqueue(Sessions, new GetSessionsRs([existing]));
        var result = await new OwlAgentService(Options(), api).StartAsync(Request() with
        {
            TaskId = "T-13", OnConflict = "resume"
        });
        Assert.Equal("stopped-task-1", result.Session.InternalSessionId);
        Assert.Equal(31, result.LastSeq);
        Assert.Empty(api.BodiesOf<StartSessionRq>(Start));
        // Caller may now use owl_agent_resume with the returned handle + next message.
    }
    [Fact]
    public async Task TaskConflictReplaceStopsTheOldSessionBeforeStartingTheNewOne()
    {
        var existing = TaskSession("task-old", AgentSessionStatus.Idle);
        var replacement = TaskSession("task-new", AgentSessionStatus.Queued);
        var api = Catalog()
            .Enqueue(Sessions, new GetSessionsRs([existing]))
            .Enqueue(Stop, (object?)null)
            // La primera lectura confirma la parada de la vieja; la segunda, el arranque de la nueva.
            .Enqueue(Output,
                new GetSessionOutputRs([], 0, null, existing with { Status = AgentSessionStatus.Stopped }),
                new GetSessionOutputRs([], 0, null, replacement with { Status = AgentSessionStatus.Running }))
            .Enqueue(Start, new StartSessionRs(replacement));

        var result = await new OwlAgentService(Options(), api).StartAsync(Request() with
        {
            TaskId = "T-13",
            OnConflict = "replace",
            IdempotencyKey = "replacement-request"
        });

        Assert.Equal("task-new", result.Session.InternalSessionId);
        var start = Assert.Single(api.BodiesOf<StartSessionRq>(Start));
        Assert.Equal("task", start.ExternalRefType);
        Assert.Equal("T-13", start.ExternalRefId);
        Assert.Equal("replacement-request", start.IdempotencyKey);
        Assert.True(
            api.Calls.FindIndex(call => call.Path.Equals(Stop, StringComparison.OrdinalIgnoreCase)) <
            api.Calls.FindIndex(call => call.Path.Equals(Start, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task TaskIdCannotCompeteWithAnotherExternalReference()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            new OwlAgentService(Options(), new FakeOwlApiClient()).StartAsync(Request() with
            {
                TaskId = "T-13",
                ExternalRefType = "ticket",
                ExternalRefId = "DEMO-13"
            }));

        Assert.Contains("cannot be combined", exception.Message);
    }

    // Fin de turno en claude y grok es Idle, no Completed: si la espera no lo aceptara, no terminaria
    // nunca.
    [Fact]
    public async Task WaitStopsWhenTheTurnEndsInIdleAndFoldsWhatArrived()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(
                Output,
                new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Running)),
                new GetSessionOutputRs(
                    [Row(1, "Hola ", "m1", "part")], 1, null, Session(AgentSessionStatus.Running)),
                new GetSessionOutputRs(
                    [Row(2, "mundo", "m1", "final")], 2, null, Session(AgentSessionStatus.Idle)));

        var result = await new OwlAgentService(Options(), api).StartAsync(
            Request() with { Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30)) });

        Assert.True(result.Waited);
        Assert.False(result.TimedOut);
        Assert.Equal(AgentSessionStatus.Idle, result.Session.Status);
        Assert.Equal("Hola mundo", Assert.Single(result.Messages).Text);
        Assert.Equal(2, result.LastSeq);
    }

    [Fact]
    public async Task WaitStopsOnFailedAndKeepsTheReason()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(Output, new GetSessionOutputRs(
                [Row(1, "haz algo", "u1", "final", stream: "user")],
                1,
                null,
                Session(AgentSessionStatus.Failed) with { StatusReason = "grok sin login" }));

        var result = await new OwlAgentService(Options(), api).StartAsync(
            Request() with { Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30)) });

        Assert.False(result.TimedOut);
        Assert.Equal(AgentSessionStatus.Failed, result.Session.Status);
        Assert.Equal("grok sin login", result.Session.StatusReason);
    }

    [Fact]
    public async Task AnExhaustedWaitReportsTimeoutWithTheHandleInsteadOfFailing()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(Output, new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Running)));

        var result = await new OwlAgentService(Options(), api).StartAsync(
            Request() with { Wait = new AgentWaitOptions(TimeSpan.FromMilliseconds(1)) });

        Assert.True(result.TimedOut);
        Assert.Equal("s1", result.Session.InternalSessionId);
    }

    [Fact]
    public async Task AnActiveTurnWithoutProgressReturnsControlAsInactive()
    {
        var api = new FakeOwlApiClient().Enqueue(
            Output,
            new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Running)));

        var result = await new OwlAgentService(Options(), api).GetOutputAsync(new AgentOutputRequest
        {
            InternalSessionId = "s1",
            RequireProgress = true,
            Wait = new AgentWaitOptions(
                Timeout: TimeSpan.FromSeconds(1),
                InactivityTimeout: TimeSpan.FromMilliseconds(5))
        });

        Assert.True(result.Waited);
        Assert.True(result.Inactive);
        Assert.False(result.TimedOut);
        Assert.Equal(AgentSessionStatus.Running, result.Session!.Status);
    }

    [Theory]
    [InlineData(AgentSessionStatus.Queued, AgentSessionStatus.Idle)]
    [InlineData(AgentSessionStatus.Starting, AgentSessionStatus.Idle)]
    [InlineData(AgentSessionStatus.Running, AgentSessionStatus.Idle)]
    [InlineData(AgentSessionStatus.Running, AgentSessionStatus.Completed)]
    public async Task AReconciledRestingStateNeedsNewAgentOutputToFinishTheWait(
        AgentSessionStatus active, AgentSessionStatus resting)
    {
        var api = new FakeOwlApiClient().Enqueue(
            Output,
            new GetSessionOutputRs([], 1, null, Session(active)),
            new GetSessionOutputRs([], 1, null,
                Session(resting) with { StatusReason = "reconcile" }),
            new GetSessionOutputRs(
                [Row(2, "haz algo", "u1", "final", stream: "user")],
                2, null, Session(resting)),
            new GetSessionOutputRs(
                [Row(3, "listo", "m1", "final")], 3, null, Session(resting)));

        var result = await new OwlAgentService(Options(), api).GetOutputAsync(new AgentOutputRequest
        {
            InternalSessionId = "s1",
            AfterSeq = 1,
            RequireProgress = true,
            Wait = new AgentWaitOptions(TimeSpan.FromSeconds(1))
        });

        Assert.False(result.TimedOut);
        Assert.False(result.Inactive);
        Assert.Equal(3, result.LastSeq);
        Assert.Equal("listo", Assert.Single(result.Messages, message => message.Stream == "agent").Text);
        Assert.Contains(result.Messages, message => message.Stream == "user" && message.Text == "haz algo");
        Assert.Equal(4, api.Calls.Count(call => call.Path == Output));
    }

    [Fact]
    public async Task AnAmbiguousIdleWithoutAgentOutputReturnsControlAsInactive()
    {
        var api = new FakeOwlApiClient().Enqueue(
            Output, new GetSessionOutputRs([], 1, null,
                Session(AgentSessionStatus.Idle) with { StatusReason = "reconcile" }));

        var result = await new OwlAgentService(Options(), api).GetOutputAsync(new AgentOutputRequest
        {
            InternalSessionId = "s1",
            AfterSeq = 1,
            RequireProgress = true,
            Wait = new AgentWaitOptions(
                Timeout: TimeSpan.FromSeconds(1),
                InactivityTimeout: TimeSpan.FromMilliseconds(5))
        });

        Assert.True(result.Inactive);
        Assert.False(result.TimedOut);
        Assert.Equal(1, result.LastSeq);
        Assert.Equal(AgentSessionStatus.Idle, result.Session!.Status);
    }

    // Sin espera la lectura tampoco puede aceptar un handle inexistente: la API devuelve salida vacia
    // y Session = null, que sin este control se lee como una sesion que aun no ha dicho nada.
    [Fact]
    public async Task AMissingSessionIsAlsoReportedWhenReadingWithoutWaiting()
    {
        var api = new FakeOwlApiClient().Enqueue(Output, new GetSessionOutputRs([], 0, null, null));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new OwlAgentService(Options(), api).GetOutputAsync(new AgentOutputRequest
            {
                InternalSessionId = "nope"
            }));

        Assert.Contains("does not exist", exception.Message);
    }

    [Fact]
    public async Task AMissingSessionIsReportedAsMissingInsteadOfWaitingForever()
    {
        var api = new FakeOwlApiClient().Enqueue(Output, new GetSessionOutputRs([], 0, null, null));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new OwlAgentService(Options(), api).GetOutputAsync(new AgentOutputRequest
            {
                InternalSessionId = "nope",
                Wait = new AgentWaitOptions(TimeSpan.FromSeconds(5))
            }));

        Assert.Contains("does not exist", exception.Message);
    }

    // El cursor se toma ANTES de mandar el turno: si se tomara despues, la espera podria devolver la
    // respuesta anterior como si fuera la nueva.
    [Fact]
    public async Task SendTakesTheCursorBeforeSendingTheTurn()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Output, new GetSessionOutputRs(
                [], 7, null, Session(AgentSessionStatus.Idle) with { LastSeq = 7 }))
            .Enqueue(Send, (object?)null);

        var result = await new OwlAgentService(Options(), api).SendAsync(new AgentSendRequest
        {
            InternalSessionId = "s1",
            Message = "sigue"
        });

        Assert.Equal(7, result.LastSeq);
        Assert.Equal("sigue", Assert.Single(api.BodiesOf<SendSessionMessageRq>(Send)).Message);
    }

    [Theory]
    [InlineData(AgentSessionStatus.Stopped)]
    [InlineData(AgentSessionStatus.Completed)]
    [InlineData(AgentSessionStatus.Failed)]
    public async Task ResumeSendsATurnToExistingNativeSessionWithoutStart(AgentSessionStatus status)
    {
        var stopped = Session(status) with { ExternalSessionId = "native-one", LastSeq = 9 };
        var api = new FakeOwlApiClient()
            .Enqueue(Output,
                new GetSessionOutputRs([], 9, null, stopped),
                new GetSessionOutputRs([], 9, null, stopped))
            .Enqueue(Send, (object?)null);
        var result = await new OwlAgentService(Options(), api).ResumeAsync(new AgentSendRequest
        {
            InternalSessionId = "s1", Message = "continue from your last step",
            IdempotencyKey = "resume-unique-key"
        });
        Assert.Equal(9, result.LastSeq);
        var request = Assert.Single(api.BodiesOf<SendSessionMessageRq>(Send));
        Assert.Equal("turn", request.Kind);
        Assert.Equal("s1", request.InternalSessionId);
        Assert.Equal("resume-unique-key", request.IdempotencyKey);
        Assert.Empty(api.BodiesOf<StartSessionRq>("api/v1/agents/sessions/start"));
    }

    [Fact]
    public async Task ResumeRejectsRunningSessionBeforeDispatch()
    {
        var api = new FakeOwlApiClient().Enqueue(Output,
            new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Running)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new OwlAgentService(Options(), api).ResumeAsync(new AgentSendRequest
                { InternalSessionId = "s1", Message = "continue" }));
        Assert.Empty(api.BodiesOf<SendSessionMessageRq>(Send));
    }

    [Fact]
    public async Task ResumeRejectsStoppedSessionWithoutNativeHandle()
    {
        var api = new FakeOwlApiClient().Enqueue(Output,
            new GetSessionOutputRs([], 0, null,
                Session(AgentSessionStatus.Stopped) with { ExternalSessionId = null }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new OwlAgentService(Options(), api).ResumeAsync(new AgentSendRequest
                { InternalSessionId = "s1", Message = "continue" }));
        Assert.Empty(api.BodiesOf<SendSessionMessageRq>(Send));
    }
    [Fact]
    public async Task FollowUpKindKeepsTheCasingTheApiExpects()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Output, new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Running)))
            .Enqueue(Send, (object?)null);

        await new OwlAgentService(Options(), api).SendAsync(new AgentSendRequest
        {
            InternalSessionId = "s1",
            Message = "sigue",
            Kind = "followup"
        });

        Assert.Equal("followUp", Assert.Single(api.BodiesOf<SendSessionMessageRq>(Send)).Kind);
    }

    [Fact]
    public async Task AnUnknownKindIsRejected()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), new FakeOwlApiClient()).SendAsync(new AgentSendRequest
            {
                InternalSessionId = "s1",
                Message = "sigue",
                Kind = "shout"
            }));

        Assert.Contains("auto, turn, steer, followUp", exception.Message);
    }

    // El endpoint de cambios de fichero no tiene cursor: devuelve la cronologia entera y el recorte
    // por --after-seq lo hace owl.
    [Fact]
    public async Task FileChangesAreTrimmedLocallyBecauseTheEndpointHasNoCursor()
    {
        var api = new FakeOwlApiClient().Enqueue(
            "api/v1/agents/sessions/file-changes",
            new GetSessionFileChangesRs(
            [
                new SessionFileChangeData(1, "a.cs"),
                new SessionFileChangeData(2, "b.cs"),
                new SessionFileChangeData(3, "c.cs")
            ]));

        var result = await new OwlAgentService(Options(), api).GetFileChangesAsync("s1", 1, default);

        Assert.Equal(["b.cs", "c.cs"], result.Changes.Select(change => change.Path));
        Assert.Equal(3, result.LastSeq);
    }

    // El endpoint de stop responde 204 en cuanto acepta el comando; el manager interrumpe y mata el
    // proceso despues. Sin confirmar, owl reportaria el estado ANTERIOR a la parada.
    [Fact]
    public async Task StopWaitsForTheStateToReflectTheStopBeforeReportingIt()
    {
        var api = new FakeOwlApiClient()
            .Enqueue("api/v1/agents/sessions/stop", (object?)null)
            .Enqueue(
                Output,
                new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Running)),
                new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Stopped)));

        var result = await new OwlAgentService(Options(), api).StopAsync("s1", default);

        Assert.Equal(AgentSessionStatus.Stopped, result.Session!.Status);
    }

    // --follow es quedarse mirando: el Idle que ya hubiera no lo cierra, espera a que el agente
    // escriba. Es la diferencia con un --wait a secas, que pregunta por el turno en curso.
    [Fact]
    public async Task FollowKeepsWatchingUntilTheAgentWrites()
    {
        var api = new FakeOwlApiClient().Enqueue(
            Output,
            new GetSessionOutputRs([], 5, null, Session(AgentSessionStatus.Idle)),
            new GetSessionOutputRs(
                [Row(6, "listo", "m1", "final")], 6, null, Session(AgentSessionStatus.Idle)));

        var result = await new OwlAgentService(Options(), api).GetOutputAsync(new AgentOutputRequest
        {
            InternalSessionId = "s1",
            AfterSeq = 5,
            RequireProgress = true,
            Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30))
        });

        Assert.False(result.TimedOut);
        Assert.Equal("listo", Assert.Single(result.Messages).Text);
    }

    // Con una sola maquina viva no hay que teclearla: la API la exige, pero owl la resuelve.
    [Fact]
    public async Task TheOnlyLiveMachineIsResolvedWithoutTypingIt()
    {
        var api = Catalog().Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request());

        Assert.Equal("PRIMARY", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).MachineId);
    }

    [Fact]
    public async Task WithSeveralMachinesAndNoLocalMatchTheApiResolvesTheMachine()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Machines, new GetMachinesRs([Machine("A"), Machine("B")]))
            .Enqueue(Configs, new GetAgentConfigsRs([Config()]))
            .Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api, new FakeHostIdentity("PRIMARY")).StartAsync(Request());

        // Ninguna de las dos es este host y no hay forma de elegir bien aqui, asi que se manda vacio
        // y decide la API con su runtime local. Antes se fallaba pidiendo --machine, justo cuando el
        // llamador tampoco sabia que nombre poner.
        Assert.Equal("", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).MachineId);
    }

    // Sin ninguna maquina registrada tampoco se falla aqui: el arranque va igual con la maquina
    // vacia y es la API quien dice si tiene runtime o no.
    [Fact]
    public async Task WithNoRegisteredMachineTheStartStillReachesTheApi()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Machines, new GetMachinesRs([]))
            .Enqueue(Configs, new GetAgentConfigsRs([Config()]))
            .Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(Request());

        Assert.Equal("", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).MachineId);
    }

    // Un turno recien mandado sigue marcado Idle hasta que el manager lo mueve a Running: aceptar
    // ese primer Idle devolveria antes de que el agente escriba nada.
    [Fact]
    public async Task WaitDoesNotMistakeTheIdleFromBeforeTheTurnForItsEnd()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(
                Output,
                new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Idle)),
                new GetSessionOutputRs(
                    [Row(1, "haz algo", "u1", "final", stream: "user")], 1, null, Session(AgentSessionStatus.Idle)),
                new GetSessionOutputRs(
                    [Row(2, "listo", "m1", "final")], 2, null, Session(AgentSessionStatus.Idle)));

        var result = await new OwlAgentService(Options(), api).StartAsync(
            Request() with { Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30)) });

        Assert.False(result.TimedOut);
        Assert.Equal(2, result.LastSeq);
        Assert.Contains(result.Messages, message => message.Text == "listo");
    }

    // Codex no descansa en Idle sino en Completed, asi que el Completed del turno anterior tampoco
    // puede darse por el final del turno recien pedido.
    [Fact]
    public async Task WaitDoesNotMistakeTheCompletedFromBeforeTheTurnForItsEnd()
    {
        var api = Catalog()
            .Enqueue(Start, new StartSessionRs(Session()))
            .Enqueue(
                Output,
                new GetSessionOutputRs([], 0, null, Session(AgentSessionStatus.Completed)),
                new GetSessionOutputRs(
                    [Row(1, "haz algo", "u1", "final", stream: "user")],
                    1,
                    null,
                    Session(AgentSessionStatus.Completed)),
                new GetSessionOutputRs(
                    [Row(2, "listo", "m1", "final")], 2, null, Session(AgentSessionStatus.Completed)));

        var result = await new OwlAgentService(Options(), api).StartAsync(
            Request() with { Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30)) });

        Assert.False(result.TimedOut);
        Assert.Equal(2, result.LastSeq);
        Assert.Contains(result.Messages, message => message.Text == "listo");
    }

    // En cambio un output --wait sobre una sesion ya parada no pidio ningun turno: debe volver ya.
    [Fact]
    public async Task OutputWaitOnAnAlreadyStoppedSessionReturnsAtOnce()
    {
        var api = new FakeOwlApiClient().Enqueue(
            Output, new GetSessionOutputRs([], 5, null, Session(AgentSessionStatus.Idle)));

        var result = await new OwlAgentService(Options(), api).GetOutputAsync(new AgentOutputRequest
        {
            InternalSessionId = "s1",
            AfterSeq = 5,
            Wait = new AgentWaitOptions(TimeSpan.FromSeconds(30))
        });

        Assert.False(result.TimedOut);
        Assert.Equal(AgentSessionStatus.Idle, result.Session!.Status);
    }

    // owl.Agent guarda el LlmTypeID, no el proveedor: sin resolverlo contra el catalogo, la config
    // guardada no basta para arrancar una sesion.
    [Fact]
    public async Task AgentConfigsResolveTheirModelIntoProviderAndModelId()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Configs, new GetAgentConfigsRs(
            [
                Config(defaultThinking: "medium"),
                new AgentConfigData(3, 900, "", "sin catalogo")
            ]))
            .Enqueue(ConfigPrompts, new GetAgentPromptsRs(
                [new AgentPromptData(2, 2, 7, "demo_translate_web")]));

        var result = await new OwlAgentService(Options(), api)
            .GetAgentListAsync(includePrompts: true, CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.True(result.IncludePrompts);

        var resolved = result.Agents.Single(agent => agent.AgentConfigID == 2);
        Assert.Equal("grok", resolved.Provider);
        Assert.Equal("grok-4.6", resolved.ModelId);
        Assert.Equal(new[] { "low", "medium", "high" }, resolved.ThinkingOptions);
        Assert.Equal("medium", resolved.DefaultThinking);
        Assert.Equal("demo_translate_web", Assert.Single(resolved.Prompts).Name);

        // La API devuelve la fila ya resuelta: cruzar el catalogo de modelos aparte costaba una
        // llamada de mas en cada listado y en cada arranque.
        Assert.DoesNotContain(api.Calls, call => call.Path.Contains("llmtypes", StringComparison.Ordinal));

        // Un LlmTypeID que ya no esta en el catalogo sale sin proveedor, no con uno inventado.
        var orphan = result.Agents.Single(agent => agent.AgentConfigID == 3);
        Assert.Equal("", orphan.Provider);
        Assert.Null(orphan.ModelId);
        Assert.Empty(orphan.ThinkingOptions);
    }

    [Fact]
    public async Task AgentConfigsCanSkipThePromptCallPerAgent()
    {
        var api = new FakeOwlApiClient()
            .Enqueue(Configs, new GetAgentConfigsRs([Config()]));

        var result = await new OwlAgentService(Options(), api)
            .GetAgentListAsync(includePrompts: false, CancellationToken.None);

        Assert.Empty(Assert.Single(result.Agents).Prompts);
        Assert.False(result.IncludePrompts);
        Assert.DoesNotContain(api.Calls, call => call.Path.Contains("prompts", StringComparison.Ordinal));
    }

    private static OwlOptions Options() => OwlOptions.FromEnvironment() with
    {
        AgentPollInterval = TimeSpan.FromMilliseconds(1),
        AgentWaitTimeout = TimeSpan.FromSeconds(30)
    };

    // ---- Biblioteca de prompts (owl.Prompt) ----

    // El listado corto no lleva el cuerpo de las plantillas: la biblioteca entera con los textos no
    // cabe en el limite de tokens de un cliente MCP.
    [Fact]
    public async Task PromptsComeBackSortedByNameAndWithoutTheirTextUnlessAsked()
    {
        var library = new GetPromptsRs([
            new PromptData(8, "demo_code", "# Code\nSigue el plan."),
            new PromptData(7, "demo_plan", "# Plan")
        ]);
        var api = new FakeOwlApiClient().Enqueue(Prompts, library, library, library);
        var service = new OwlAgentService(Options(), api);

        var listing = await service.GetPromptsAsync(null, includeValue: false, CancellationToken.None);
        Assert.Equal(["demo_code", "demo_plan"], listing.Prompts.Select(prompt => prompt.Name));
        Assert.All(listing.Prompts, prompt => Assert.Null(prompt.Value));
        Assert.Equal("# Code", listing.Prompts[0].FirstLine);
        Assert.Equal(21, listing.Prompts[0].Length);

        var full = await service.GetPromptsAsync(null, includeValue: true, CancellationToken.None);
        Assert.True(full.IncludeValue);
        Assert.All(full.Prompts, prompt => Assert.NotNull(prompt.Value));

        // Pedir uno por id es pedir su texto.
        var one = await service.GetPromptsAsync(7, includeValue: false, CancellationToken.None);
        Assert.True(one.IncludeValue);
        Assert.Equal("# Plan", Assert.Single(one.Prompts).Value);
    }

    [Fact]
    public async Task CreatingAPromptSendsNameAndTextAndReturnsTheStoredRow()
    {
        var api = new FakeOwlApiClient().Enqueue(
            "api/v1/agents/prompts", new AddPromptRs(new PromptData(9, "demo_test", "# Test")));

        var result = await new OwlAgentService(Options(), api)
            .CreatePromptAsync(" demo_test ", " # Test ", CancellationToken.None);

        var body = Assert.Single(api.BodiesOf<AddPromptRq>("api/v1/agents/prompts"));
        Assert.Equal("demo_test", body.Name);
        Assert.Equal("# Test", body.Value);
        Assert.True(result.Created);
        Assert.Equal(9, result.Prompt.PromptID);
    }

    // El contrato de la API reemplaza nombre y texto a la vez, asi que lo que no se pasa se rellena
    // con lo guardado: renombrar no obliga a reenviar el cuerpo.
    [Fact]
    public async Task UpdatingOnlyTheNameKeepsTheStoredText()
    {
        var api = new FakeOwlApiClient().Enqueue(
            Prompts, new GetPromptsRs([new PromptData(7, "demo_plan", "# Plan")]));

        var result = await new OwlAgentService(Options(), api)
            .UpdatePromptAsync(7, "demo_plan_v2", null, CancellationToken.None);

        var body = Assert.Single(api.BodiesOf<UpdatePromptRq>("api/v1/agents/prompts"));
        Assert.Equal(7, body.PromptID);
        Assert.Equal("demo_plan_v2", body.Name);
        Assert.Equal("# Plan", body.Value);
        Assert.False(result.Created);
    }

    [Fact]
    public async Task UpdatingAPromptThatDoesNotExistFailsBeforeWriting()
    {
        var api = new FakeOwlApiClient().Enqueue(Prompts, new GetPromptsRs([]));
        var service = new OwlAgentService(Options(), api);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdatePromptAsync(99, "x", null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdatePromptAsync(7, null, null, CancellationToken.None));
        Assert.Empty(api.BodiesOf<UpdatePromptRq>("api/v1/agents/prompts"));
    }

    // ---- Presets de sesion (owl.AgentSessionConfig) ----

    [Fact]
    public async Task SessionConfigsComeBackSortedAndDevOnlyNarrowsThem()
    {
        var api = new FakeOwlApiClient().Enqueue(
            SessionConfigs,
            new GetAgentSessionConfigsRs([DevPreset(), LoosePreset()]),
            new GetAgentSessionConfigsRs([DevPreset(), LoosePreset()]));
        var service = new OwlAgentService(Options(), api);

        var all = await service.GetSessionConfigsAsync(devOnly: false, CancellationToken.None);
        Assert.Equal(2, all.Count);
        Assert.False(all.DevOnly);

        var dev = await service.GetSessionConfigsAsync(devOnly: true, CancellationToken.None);
        Assert.True(dev.DevOnly);
        var only = Assert.Single(dev.SessionConfigs);
        Assert.Equal("Plan de ticket", only.Name);
        Assert.True(only.IsDevSession);
    }

    // El preset aporta el agente y la plantilla: la plantilla va delante y el texto de la llamada
    // detras, y el PromptID viaja para poder auditar con que se arranco.
    [Fact]
    public async Task AStartFromASessionConfigTakesItsAgentAndPrependsItsPrompt()
    {
        var api = Catalog()
            .Enqueue(SessionConfigs, new GetAgentSessionConfigsRs([DevPreset()]))
            .Enqueue(Prompts, new GetPromptsRs([new PromptData(7, "demo_plan", "Sigue el plan.")]))
            .Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(
            Request() with { Agent = null, SessionConfig = "Plan de ticket" });

        var body = Assert.Single(api.BodiesOf<StartSessionRq>(Start));
        Assert.Equal("Sigue el plan.\n\nhaz algo", body.Prompt);
        Assert.Equal(169, body.LlmTypeID);
        Assert.Equal(7, body.PromptID);
        Assert.NotNull(body.Metadata);
        Assert.Equal("1", body.Metadata!["sessionConfigId"]);
        Assert.Equal("true", body.Metadata["isDevSession"]);
        Assert.Equal("Plan", body.Metadata["ticketStatus"]);
    }

    // Sin prompt en la llamada arranca solo con la plantilla del preset.
    [Fact]
    public async Task ASessionConfigCanCarryTheWholePrompt()
    {
        var api = Catalog()
            .Enqueue(SessionConfigs, new GetAgentSessionConfigsRs([DevPreset()]))
            .Enqueue(Prompts, new GetPromptsRs([new PromptData(7, "demo_plan", "Sigue el plan.")]))
            .Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(
            Request() with { Agent = null, Prompt = null, SessionConfig = "1" });

        Assert.Equal("Sigue el plan.", Assert.Single(api.BodiesOf<StartSessionRq>(Start)).Prompt);
    }

    // El preset es un punto de partida: el agente explicito manda, y por eso el AgentID del preset
    // (que no esta en el catalogo) no hace fallar el arranque.
    [Fact]
    public async Task AnExplicitAgentWinsOverTheOneInTheSessionConfig()
    {
        var api = Catalog()
            .Enqueue(SessionConfigs, new GetAgentSessionConfigsRs(
                [DevPreset() with { AgentID = 404, PromptID = null, PromptName = null }]))
            .Enqueue(Start, new StartSessionRs(Session()))
            .StartConfirmed();

        await new OwlAgentService(Options(), api).StartAsync(
            Request() with { SessionConfig = "Plan de ticket" });

        Assert.Equal(169, Assert.Single(api.BodiesOf<StartSessionRq>(Start)).LlmTypeID);
    }

    [Fact]
    public async Task AnUnknownSessionConfigListsTheStoredOnes()
    {
        var api = Catalog().Enqueue(
            SessionConfigs, new GetAgentSessionConfigsRs([DevPreset(), LoosePreset()]));

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), api).StartAsync(
                Request() with { SessionConfig = "no existe" }));

        Assert.Contains("Unknown session config 'no existe'", exception.Message);
        Assert.Contains("Plan de ticket (#1)", exception.Message);
    }

    // Un preset sin prompt no puede arrancar una sesion vacia: el error dice de que preset se trata.
    [Fact]
    public async Task ASessionConfigWithoutAPromptStillNeedsOneInTheCall()
    {
        var api = Catalog().Enqueue(SessionConfigs, new GetAgentSessionConfigsRs([LoosePreset()]));

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), api).StartAsync(
                Request() with { Agent = null, Prompt = null, SessionConfig = "Suelto" }));

        Assert.Contains("Suelto", exception.Message);
        Assert.Contains("carries no prompt", exception.Message);
    }

    [Fact]
    public async Task AStartWithoutPromptAndWithoutSessionConfigIsRefused()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => new OwlAgentService(Options(), Catalog()).StartAsync(Request() with { Prompt = null }));

        Assert.Contains("needs a prompt", exception.Message);
    }

    private static AgentSessionConfigData DevPreset() =>
        new(1, "Plan de ticket", 2, "demo-translations", 7, "demo_plan", 1, "Plan", true);

    private static AgentSessionConfigData LoosePreset() =>
        new(2, "Suelto", 2, "demo-translations");

    private static AgentStartRequest Request() => new()
    {
        Agent = "demo-translations",
        Destination = new AgentDestination(Repo: @"C:\repo"),
        Prompt = "haz algo",
        Thinking = "high"
    };

    // El arranque ya no pide catalogo de proveedores ni de modelos: la configuracion de owl.Agent
    // llega resuelta de la API y es la unica fuente del proveedor, del modelo y del thinking.
    private static FakeOwlApiClient Catalog(
        string? defaultThinking = null, string? thinkingOptions = "low,medium,high") =>
        new FakeOwlApiClient()
            .Enqueue(Machines, new GetMachinesRs([Machine("PRIMARY")]))
            .Enqueue(Configs, new GetAgentConfigsRs([Config(defaultThinking, thinkingOptions)]));

    private static AgentConfigData Config(
        string? defaultThinking = null, string? thinkingOptions = "low,medium,high") =>
        new(2, 169, "grok-4.6", "demo-translations", null, defaultThinking, "grok", "grok-4.6",
            thinkingOptions);

    private static MachineData Machine(string id, bool online = true) =>
        new(MachineId: id, IsOnline: online, RuntimeAvailable: online);

    private static AgentSessionData Session(AgentSessionStatus status = AgentSessionStatus.Queued) =>
        new(InternalSessionId: "s1", Provider: "grok", Repo: @"C:\repo", Status: status);

    private static AgentSessionData TaskSession(string internalSessionId, AgentSessionStatus status) =>
        Session(status) with
        {
            InternalSessionId = internalSessionId,
            IdempotencyKey = internalSessionId + "-request",
            ExternalRefType = "task",
            ExternalRefId = "T-13",
            CreatedAt = DateTime.UtcNow
        };

    private static SessionOutputData Row(
        long seq, string chunk, string messageId, string phase, string stream = "agent") =>
        new(InternalSessionId: "s1", Seq: seq, Stream: stream, Chunk: chunk, MessageId: messageId,
            Phase: phase);
}
