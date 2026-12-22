using System.Globalization;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Core.Services;

/// <summary>
/// El motor de sesiones de agente visto desde consola. Todo el trabajo real (arrancar el CLI del
/// proveedor, mantener el proceso, persistir la salida) lo hace OwlAgents.Api: aqui solo se resuelve
/// lo que el usuario escribe (proveedor, modelo, thinking, destino) y se espera al fin del turno
/// leyendo la salida incremental.
///
/// Se usa el prefijo versionado <c>/api/v1/agents</c>. El historico <c>/api/agents</c> comparte
/// handlers y sigue siendo el que llaman OwlDesktop y OwlMobile.
/// </summary>
public sealed partial class OwlAgentService(OwlOptions options, IOwlApiClient api, IHostIdentity? hostIdentity = null)
{
    private readonly IHostIdentity host = hostIdentity ?? HostIdentity.Current;


    private const string Agents = "api/v1/agents";

    /// <summary>
    /// Nivel con el que se arranca cuando ni la llamada ni el agente dicen otra cosa. Vive aqui y no
    /// como DEFAULT de la columna para poder cambiarlo sin migrar datos: en owl.Agent, NULL sigue
    /// significando "hereda", no "high".
    /// </summary>
    private const string DefaultThinking = "high";

    /// <summary>
    /// Configuraciones de agente (<c>owl.Agent</c>). Estas rutas no tienen version: las publica
    /// <c>AgentConfigEndpoints</c> solo bajo <c>/api/agents</c>, al reves que las de sesion.
    /// </summary>
    private const string AgentConfigs = "api/agents/configs";

    /// <summary>
    /// Estados en los que el backend ya no esta produciendo el turno. <c>Idle</c> cuenta: en claude
    /// y grok el fin de una respuesta es Idle, no Completed (ver README de OwlAgents).
    /// </summary>
    private static readonly AgentSessionStatus[] TerminalStates =
    [
        AgentSessionStatus.Idle,
        AgentSessionStatus.Completed,
        AgentSessionStatus.Stopped,
        AgentSessionStatus.Failed
    ];

    /// <summary>
    /// Estados en los que una sesion viva descansa entre turnos, y que por tanto pueden ser todavia
    /// los de ANTES del turno que se acaba de pedir: claude y grok descansan en <c>Idle</c> y codex
    /// en <c>Completed</c>. Ninguno de los dos prueba que el turno haya terminado.
    /// </summary>
    private static readonly AgentSessionStatus[] RestingStates =
    [
        AgentSessionStatus.Idle,
        AgentSessionStatus.Completed
    ];

    /// <summary>
    /// Stream de la burbuja del mensaje del usuario. La escribe el Business ANTES de despachar el
    /// turno, asi que aparece aunque el agente todavia no haya arrancado: no vale como senal de que
    /// el turno empezo.
    /// </summary>
    private const string UserStream = "user";

    /// <summary>Estados en los que una parada ya se hizo efectiva.</summary>
    private static readonly AgentSessionStatus[] StoppedStates =
    [
        AgentSessionStatus.Stopped,
        AgentSessionStatus.Completed,
        AgentSessionStatus.Failed
    ];

    /// <summary>
    /// Estados en los que el manager todavia no ha tocado la sesion: la API persistio la fila pero el
    /// CLI del proveedor aun no ha arrancado. Una sesion recien creada se queda aqui unos segundos, y
    /// mientras tanto es indistinguible de una sesion viva en reposo, porque ninguna produce salida.
    /// </summary>
    private static readonly AgentSessionStatus[] PreRunStates =
    [
        AgentSessionStatus.Unknown,
        AgentSessionStatus.Queued,
        AgentSessionStatus.Starting
    ];

    /// <summary>Estados que prueban que el CLI arranco, aunque el turno ya haya terminado.</summary>
    private static readonly AgentSessionStatus[] RunningStates =
    [
        AgentSessionStatus.Running,
        AgentSessionStatus.Idle,
        AgentSessionStatus.Completed
    ];

    /// <summary>
    /// Cuanto se espera a que la parada se refleje. Los managers interrumpen y matan el proceso a
    /// los 5 s, asi que por debajo de eso el resultado casi siempre seria el estado anterior.
    /// </summary>
    private static readonly TimeSpan StopConfirmation = TimeSpan.FromSeconds(10);


    public async Task<AgentSessionListResult> GetSessionsAsync(
        bool includeCompleted, string? machineId, CancellationToken cancellationToken, int limit = 0,
        string? workspaceId = null, int offset = 0, bool onlyUnassigned = false, bool includeContent = false, int? agentsGroupId = null)
    {
        if (limit is < 0 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset is < 0 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(offset));
        if (onlyUnassigned && !string.IsNullOrWhiteSpace(workspaceId))
            throw new ArgumentException("workspaceId and onlyUnassigned cannot be combined.");
        if (limit == 0 && (offset > 0 || !string.IsNullOrWhiteSpace(workspaceId) || onlyUnassigned))
            throw new ArgumentException("Paging limit is required when filtering or specifying an offset.");

        var rq = new GetSessionsRq
        {
            IncludeCompleted = includeCompleted, MachineId = Trim(machineId),
            Limit = limit > 0 ? limit : null, Offset = offset,
            WorkspaceId = Trim(workspaceId), OnlyUnassigned = onlyUnassigned,
            IncludeContent = limit == 0 || includeContent,
            AgentsGroupID = agentsGroupId
        };
        var response = await api.PostAsync<GetSessionsRq, GetSessionsRs>($"{Agents}/sessions/search", rq, cancellationToken);
        var sessions = response.Sessions ?? [];
        // Older APIs return only Sessions and do not support server-side paging.
        // Preserve correct client pagination when reading one during a rolling deployment.
        var total = response.Total ?? sessions.Count;
        IReadOnlyList<AgentSessionData> page = response.Total.HasValue || limit == 0
            ? sessions
            : sessions.OrderByDescending(s => s.CreatedAt ?? DateTime.MinValue)
                .ThenByDescending(s => s.InternalSessionId, StringComparer.Ordinal)
                .Skip(offset).Take(limit).ToArray();
        var more = limit > 0 && (long)offset + page.Count < total;
        return new AgentSessionListResult(page, page.Count, includeCompleted, rq.MachineId,
            total, Truncated: more, WorkspaceId: rq.WorkspaceId, Offset: offset,
            NextOffset: more ? offset + page.Count : null, HasMore: more,
            OnlyUnassigned: onlyUnassigned);
    }
    public async Task<AgentStartResult> StartAsync(
        AgentStartRequest request,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sessionConfig = Trim(request.SessionConfig);
        // Con preset el texto puede salir de la plantilla, asi que el prompt del llamador solo es
        // obligatorio cuando no hay preset del que sacarlo. El caso "preset sin prompt y llamada sin
        // prompt" se rechaza al componer, que es cuando ya se sabe.
        if (string.IsNullOrWhiteSpace(request.Prompt) && sessionConfig is null)
        {
            throw new ArgumentException(
                "A session needs a prompt, or a sessionConfig that carries one.", nameof(request));
        }

        ValidateDestination(request.Destination);

        var idempotencyKey = Trim(request.IdempotencyKey);
        var taskId = Trim(request.TaskId);
        var onConflict = NormalizeConflictPolicy(request.OnConflict, taskId);
        var externalRefType = Trim(request.ExternalRefType);
        var externalRefId = Trim(request.ExternalRefId);
        if (taskId is not null && (externalRefType is not null || externalRefId is not null))
        {
            throw new ArgumentException(
                "taskId cannot be combined with externalRefType/externalRefId.", nameof(request));
        }

        if (idempotencyKey is not null || taskId is not null)
        {
            var sessions = (await GetSessionsAsync(
                includeCompleted: true, machineId: null, cancellationToken)).Sessions;

            // La idempotencia de request manda sobre la politica de tarea. Un retry de replace con
            // la misma clave debe devolver SU sesion, no detenerla y dejarla inutilizable.
            var replay = idempotencyKey is null
                ? null
                : sessions.FirstOrDefault(session => string.Equals(
                    session.IdempotencyKey, idempotencyKey, StringComparison.OrdinalIgnoreCase));
            if (replay is not null)
            {
                // Replay de idempotencia: no se arranca nada, asi que no hay confirmacion que
                // esperar; Running describe la sesion que ya existia.
                return new AgentStartResult(
                    // Idempotent start observes the original first turn, not the newest
                    // output already produced while the client's HTTP request was disconnected.
                    replay, request.Destination.Describe(), [], 0,
                    Running: RunningStates.Contains(replay.Status));
            }

            var conflicts = taskId is null
                ? []
                : sessions
                    .Where(session =>
                        string.Equals(session.ExternalRefType, "task", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(session.ExternalRefId, taskId, StringComparison.OrdinalIgnoreCase) &&
                        (session.Status is not (AgentSessionStatus.Stopped or AgentSessionStatus.Failed) ||
                         (onConflict == "resume" && !string.IsNullOrWhiteSpace(session.ExternalSessionId))))
                    .OrderByDescending(session => session.CreatedAt)
                    .ToList();

            if (conflicts.Count > 0)
            {
                if (onConflict == "reject")
                {
                    var details = string.Join(", ", conflicts.Select(session =>
                        $"{session.InternalSessionId} ({session.Status})"));
                    throw new InvalidOperationException(
                        $"Task '{taskId}' already has a reusable session: {details}. " +
                        "Use onConflict=resume or onConflict=replace.");
                }

                if (onConflict == "resume")
                {
                    var existing = conflicts[0];
                    return new AgentStartResult(
                        existing, request.Destination.Describe(), [], existing.LastSeq,
                        Running: RunningStates.Contains(existing.Status));
                }

                foreach (var conflict in conflicts)
                {
                    var stopped = await StopAsync(conflict.InternalSessionId, cancellationToken);
                    if (stopped.Session is not null && !StoppedStates.Contains(stopped.Session.Status))
                    {
                        throw new InvalidOperationException(
                            $"Task '{taskId}' session '{conflict.InternalSessionId}' did not stop " +
                            $"(current state: {stopped.Session.Status}); replacement was not started.");
                    }
                }
            }
        }

        // El preset se resuelve despues de la idempotencia: un replay no arranca nada y no tiene por
        // que pagar la llamada al catalogo.
        var preset = sessionConfig is null
            ? null
            : ResolveSessionConfig(
                await GetSessionConfigCatalogAsync(cancellationToken), sessionConfig);

        // Con preset y agente explicito manda el explicito: el preset es un punto de partida, no un
        // candado. El resto del preset (prompt y etiquetas) se sigue aplicando.
        var agent = ResolveAgent(
            await GetAgentCatalogAsync(includePrompts: false, cancellationToken),
            Trim(request.Agent) ?? preset?.AgentID.ToString(CultureInfo.InvariantCulture));
        var thinking = ResolveThinking(agent, request.Thinking);
        var prompt = await ComposePromptAsync(preset, request.Prompt, cancellationToken);

        var machineId = await ResolveMachineAsync(request.MachineId, cancellationToken);

        var response = await api.PostAsync<StartSessionRq, StartSessionRs>(
            $"{Agents}/sessions/start",
            new StartSessionRq
            {
                // Vacio = "la maquina de donde sale la sesion": lo resuelve la API con su runtime local.
                MachineId = machineId ?? "",
                Provider = agent.Provider,
                Repo = Trim(request.Destination.Repo) ?? "",
                Worktree = Trim(request.Destination.Worktree),
                WorkspaceId = Trim(request.Destination.WorkspaceId),
                RelativePath = Trim(request.Destination.RelativePath),
                Prompt = prompt,
                // Sin clave el backend genera una; con clave un reintento del mismo comando no
                // duplica sesion, que es la diferencia entre repetir y arrancar dos agentes.
                IdempotencyKey = idempotencyKey ?? Guid.NewGuid().ToString("N"),
                LlmTypeID = agent.LlmTypeID,
                Thinking = thinking,
                Title = Trim(request.Title),
                ExternalRefType = taskId is null ? externalRefType : "task",
                ExternalRefId = taskId ?? externalRefId,
                // Con que plantilla se arranco: la API no la interpreta, solo la audita.
                PromptID = preset?.PromptID,
                Metadata = DescribePreset(preset),
                AgentsGroupID = request.AgentsGroupId,
                ParentInternalSessionId = Trim(request.ParentInternalSessionId),
                AgentRole = Trim(request.Role),
                AgentCapabilities = request.Capabilities
            },
            cancellationToken);

        var session = response.Session
            ?? throw new InvalidDataException("OwlAgents.Api accepted the session but returned no session.");

        if (!request.Wait.ShouldWait)
        {
            // Sin espera de turno, el arranque sigue confirmando que la sesion salio de la cola: la
            // fila Queued que devuelve la API se lee como "no ha arrancado" y hace dar por fallida una
            // delegacion que en realidad funciona.
            var confirmed = await ConfirmStartedAsync(session, cancellationToken);
            return new AgentStartResult(
                confirmed.Session,
                request.Destination.Describe(),
                [],
                // The confirmation may already have seen agent output. Starting a watch from
                // that latest cursor would lose a fast completion. A new session has no prior
                // turn, therefore zero is the only safe anchor.
                0,
                Running: confirmed.Running,
                StartTimedOut: confirmed.TimedOut);
        }

        var outcome = await WaitAsync(
            session.InternalSessionId, 0, request.Wait, onDelta, requireProgress: true, cancellationToken);

        var waitedSession = outcome.Session ?? session;
        return new AgentStartResult(
            waitedSession,
            request.Destination.Describe(),
            AgentTranscript.Fold(outcome.Rows, request.Wait.Stream),
            outcome.LastSeq,
            Waited: true,
            TimedOut: outcome.TimedOut,
            Running: RunningStates.Contains(waitedSession.Status) || outcome.WaitingForInput,
            WaitingForInput: outcome.WaitingForInput,
            PendingQuestions: outcome.PendingQuestions)
        { HasMore = outcome.HasMore, ResponseLimitReached = outcome.ResponseLimitReached };
    }

    /// <summary>
    /// Espera a que el manager confirme el arranque, como maximo
    /// <c>OwlOptions.AgentStartConfirmation</c> (20 s por defecto). No espera al turno: vuelve en
    /// cuanto la sesion deja <c>Queued</c>/<c>Starting</c>, sea para ponerse a trabajar o para
    /// fallar. Si el presupuesto se agota, devuelve la sesion tal como esta y lo dice con
    /// <c>StartTimedOut</c>, que no es un fallo de la sesion sino un arranque lento.
    /// </summary>
    private async Task<(AgentSessionData Session, bool Running, bool TimedOut)> ConfirmStartedAsync(
        AgentSessionData started, CancellationToken cancellationToken)
    {
        var session = started;
        if (options.AgentStartConfirmation <= TimeSpan.Zero || !PreRunStates.Contains(session.Status))
        {
            return (session, RunningStates.Contains(session.Status), false);
        }

        var deadline = DateTime.UtcNow + options.AgentStartConfirmation;
        while (true)
        {
            if (DateTime.UtcNow >= deadline)
            {
                return (session, false, true);
            }

            await Task.Delay(options.AgentPollInterval, cancellationToken);
            var refreshed = await GetSessionAsync(started.InternalSessionId, cancellationToken);
            // Solo cuenta la fila de ESTA sesion: adoptar cualquier otra convertiria la confirmacion
            // en una forma de devolver el handle equivocado.
            if (refreshed is null || !string.Equals(
                    refreshed.InternalSessionId, started.InternalSessionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            session = refreshed;
            if (!PreRunStates.Contains(session.Status))
            {
                return (session, RunningStates.Contains(session.Status), false);
            }
        }
    }

    /// <summary>
    /// Arranca un pool completo concurrentemente. Cada miembro tiene una identidad local estable y
    /// una idempotency key derivada del pool cuando el llamador no aporta una, de modo que repetir
    /// el batch recupera las mismas sesiones en vez de duplicarlas.
    /// </summary>
    public async Task<AgentPoolStartResult> StartPoolAsync(
        string? poolId,
        IReadOnlyList<AgentPoolStartItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count is < 1 or > 16)
        {
            throw new ArgumentException("An agent pool needs between 1 and 16 members.", nameof(items));
        }

        var resolvedPoolId = Trim(poolId) ?? Guid.NewGuid().ToString("N");
        var memberIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var memberId = Trim(item.MemberId)
                ?? throw new ArgumentException("Every pool member needs memberId.", nameof(items));
            if (!memberIds.Add(memberId))
            {
                throw new ArgumentException($"Duplicate pool memberId '{memberId}'.", nameof(items));
            }
        }

        var starts = items.Select(item => StartPoolMemberAsync(
            resolvedPoolId, item, cancellationToken));
        // Los miembros arrancan y confirman en paralelo: la confirmacion de 20 s de cada uno corre a
        // la vez, asi que un pool de 16 tarda 20 s en el peor caso, no 16 veces 20 s.
        var members = await Task.WhenAll(starts);
        var started = members.Count(member => member.Start is not null);
        var running = members.Count(member => member.Start?.Running == true);
        return new AgentPoolStartResult(
            resolvedPoolId, members, members.Length, started, members.Length - started, running);
    }

    /// <summary>
    /// Espera concurrentemente y devuelve el primer miembro del pool que termina su turno. Los
    /// demas no pierden cursor: vuelven en Pending exactamente como deben pasarse a la siguiente
    /// llamada. Una tool call del padre sustituye asi todos los polls individuales.
    /// </summary>
    public async Task<AgentPoolWaitResult> WaitAnyPoolAsync(
        string poolId,
        IReadOnlyList<AgentPoolCursor> members,
        AgentWaitOptions wait,
        string? stream = null,
        CancellationToken cancellationToken = default)
    {
        var resolvedPoolId = Trim(poolId)
            ?? throw new ArgumentException("poolId is required.", nameof(poolId));
        ArgumentNullException.ThrowIfNull(members);
        if (members.Count is < 1 or > 32)
        {
            throw new ArgumentException("wait-any needs between 1 and 32 pending members.", nameof(members));
        }
        if (!wait.ShouldWait)
        {
            throw new ArgumentException("wait-any needs a positive timeout.", nameof(wait));
        }

        var memberIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            var memberId = Trim(member.MemberId)
                ?? throw new ArgumentException("Every pending member needs memberId.", nameof(members));
            var sessionId = NormalizeSessionId(member.InternalSessionId);
            if (!memberIds.Add(memberId))
            {
                throw new ArgumentException($"Duplicate pending memberId '{memberId}'.", nameof(members));
            }
            if (!sessionIds.Add(sessionId))
            {
                throw new ArgumentException($"Session '{sessionId}' appears twice in the pool.", nameof(members));
            }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var waits = members.Select(member => WaitPoolMemberAsync(
            member, wait, stream, linked.Token)).ToArray();

        AgentPoolReadyMember first;
        try
        {
            first = await await Task.WhenAny(waits);
        }
        finally
        {
            await linked.CancelAsync();
        }

        // Observa las cancelaciones de los demas para no dejar excepciones sin consumir. Sus cursores
        // originales siguen en Pending, de modo que cualquier salida leida durante la carrera se
        // recupera en la siguiente llamada.
        foreach (var pendingWait in waits)
        {
            if (pendingWait.IsCompletedSuccessfully)
            {
                continue;
            }

            try { await pendingWait; }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        }

        if (first.Output?.TimedOut == true)
        {
            return new AgentPoolWaitResult(
                resolvedPoolId, [], members.ToList(), 0, members.Count, TimedOut: true);
        }

        var keepAsking = first.Output?.WaitingForInput == true || first.Output?.HasMore == true;
        var pending = members
            .Where(member => keepAsking || !string.Equals(
                member.MemberId, first.MemberId, StringComparison.OrdinalIgnoreCase))
            .Select(member => first.Output?.HasMore == true && string.Equals(
                member.MemberId, first.MemberId, StringComparison.OrdinalIgnoreCase)
                ? member with { AfterSeq = first.Output.LastSeq } : member)
            .ToList();
        return new AgentPoolWaitResult(
            resolvedPoolId, [first], pending, 1, pending.Count);
    }

    /// <summary>
    /// Explicitly reopen a stopped/completed/failed native conversation by sending its next
    /// turn. The existing internalSessionId, native ID and history are preserved.
    /// Never creates a new Owl session or a new provider conversation.
    /// </summary>
    public async Task<AgentTurnResult> ResumeAsync(
        AgentSendRequest request,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = NormalizeSessionId(request.InternalSessionId);
        var previous = await GetSessionAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"Session '{id}' does not exist.");
        if (previous.Status is not (AgentSessionStatus.Stopped or AgentSessionStatus.Completed or AgentSessionStatus.Failed))
            throw new InvalidOperationException(
                $"Session '{id}' is {previous.Status}; resume is only for stopped or finished sessions.");
        if (string.IsNullOrWhiteSpace(previous.ExternalSessionId))
            throw new InvalidOperationException(
                $"Session '{id}' has no provider-native session ID; its history cannot be resumed.");
        return await SendAsync(request with { InternalSessionId = id, Kind = "turn" }, onDelta, cancellationToken);
    }
    public async Task<AgentTurnResult> SendAsync(
        AgentSendRequest request,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SenderSessionId is not null || request.SenderToken is not null ||
            request.ReplyHandle is not null)
            return await SendIdentifiedAsync(request, onDelta, cancellationToken);
        var sessionId = NormalizeSessionId(request.InternalSessionId);
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            throw new ArgumentException("A turn needs a message.", nameof(request));
        }

        var kind = NormalizeKind(request.Kind);

        // El cursor se toma ANTES de mandar: asi la espera solo devuelve lo que produce este turno y
        // no repite la respuesta anterior.
        var session = await GetSessionAsync(sessionId, cancellationToken);
        var cursor = session?.LastSeq ?? 0;

        await api.PostAsync<SendSessionMessageRq, object?>(
            $"{Agents}/sessions/send",
            new SendSessionMessageRq
            {
                InternalSessionId = sessionId,
                Message = request.Message,
                Kind = kind,
                IdempotencyKey = Trim(request.IdempotencyKey),
                IncludeSessionContext = request.IncludeSessionContext ? true : null
            },
            cancellationToken);

        if (!request.Wait.ShouldWait)
        {
            return new AgentTurnResult(sessionId, session, [], cursor);
        }

        var outcome = await WaitAsync(
            sessionId, cursor, request.Wait, onDelta, requireProgress: true, cancellationToken);
        return new AgentTurnResult(
            sessionId,
            outcome.Session ?? session,
            AgentTranscript.Fold(outcome.Rows, request.Wait.Stream),
            outcome.LastSeq,
            Waited: true,
            TimedOut: outcome.TimedOut,
            WaitingForInput: outcome.WaitingForInput,
            PendingQuestions: outcome.PendingQuestions)
        { HasMore = outcome.HasMore, ResponseLimitReached = outcome.ResponseLimitReached };
    }

    // Grupos de propiedad del caller, reusables entre sesiones.
    public async Task<AgentGroupResult> CreateGroupAsync(string name, string? description,
        string? policy, Dictionary<string, string>? metadata, CancellationToken ct)
    {
        var result = await api.PostAsync<CreateAgentsGroupRq, AgentsGroupRs>(
            $"{Agents}/groups", new CreateAgentsGroupRq {
                Name = Required(name, "name"), Description = Trim(description),
                MessagePolicy = Trim(policy), Metadata = metadata }, ct);
        return new AgentGroupResult(result.Group, result.Created);
    }

    public async Task<AgentGroupListResult> ListGroupsAsync(string? nameContains,
        int offset, int limit, CancellationToken ct)
    {
        if (offset < 0 || limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        var result = await api.PostAsync<GetAgentsGroupsRq, GetAgentsGroupsRs>(
            $"{Agents}/groups/search", new GetAgentsGroupsRq {
                NameContains = Trim(nameContains), Offset = offset, Limit = limit }, ct);
        var rows = result.Groups ?? [];
        var more = offset + rows.Count < result.Total;
        return new AgentGroupListResult(rows, rows.Count, result.Total, offset,
            more ? offset + rows.Count : null, more);
    }

    public async Task<AgentGroupResult> GetGroupAsync(int agentsGroupId, CancellationToken ct)
    {
        if (agentsGroupId < 1) throw new ArgumentOutOfRangeException(nameof(agentsGroupId));
        var result = await api.GetAsync<AgentsGroupRs>($"{Agents}/groups/{agentsGroupId}", ct);
        return new AgentGroupResult(result.Group);
    }

    public async Task<AgentGroupResult> UpdateGroupAsync(int groupId, string? name,
        string? description, bool clearDescription, string? policy,
        Dictionary<string, string>? metadata, bool clearMetadata, CancellationToken ct)
    {
        if (groupId < 1) throw new ArgumentOutOfRangeException(nameof(groupId));
        await api.PutAsync($"{Agents}/groups/{groupId}", new UpdateAgentsGroupRq {
            AgentsGroupID = groupId, Name = name, Description = description,
            ClearDescription = clearDescription, MessagePolicy = policy, Metadata = metadata,
            ClearMetadata = clearMetadata }, ct);
        return await GetGroupAsync(groupId, ct);
    }

    public Task<GetAgentGroupContextRs> GetGroupContextAsync(string? sessionId,
        string? token, int? groupId, bool includeCompleted, int maxMembers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId) && groupId is null)
            throw new ArgumentException("internalSessionId or agentsGroupId is required.");
        return api.PostAsync<GetAgentGroupContextRq, GetAgentGroupContextRs>(
            $"{Agents}/groups/context", new GetAgentGroupContextRq {
                InternalSessionId = Trim(sessionId), SessionToken = Trim(token),
                AgentsGroupID = groupId, IncludeCompleted = includeCompleted, MaxMembers = maxMembers }, ct);
    }

    public async Task<AgentMembershipResult> UpdateMembershipAsync(string sessionId,
        int? groupId, bool leaveGroup, string? parentId, string? role,
        string[]? capabilities, CancellationToken ct)
    {
        var result = await api.PostAsync<UpdateSessionMembershipRq, UpdateSessionMembershipRs>(
            $"{Agents}/sessions/membership", new UpdateSessionMembershipRq {
                InternalSessionId = NormalizeSessionId(sessionId), AgentsGroupID = groupId,
                LeaveGroup = leaveGroup, ParentInternalSessionId = parentId,
                AgentRole = role, AgentCapabilities = capabilities }, ct);
        return new AgentMembershipResult(result.Session);
    }

    public async Task<AgentTurnResult> SendIdentifiedAsync(AgentSendRequest request,
        Action<string>? onDelta = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sender = Trim(request.SenderSessionId) ??
            throw new ArgumentException("senderSessionId is required.");
        var token = Trim(request.SenderToken) ??
            throw new ArgumentException("senderToken is required.");
        var body = Required(request.Message, "message");
        var id = Trim(request.InternalSessionId);
        var reply = Trim(request.ReplyHandle);
        if (id is null && reply is null)
            throw new ArgumentException("internalSessionId or replyHandle required.");
        var before = id is not null ? await GetSessionAsync(id, cancellationToken) : null;
        var sent = await api.PostAsync<SendAgentMessageRq, SendAgentMessageRs>(
            $"{Agents}/sessions/agent-message", new SendAgentMessageRq {
                InternalSessionId = id, Message = body,
                IdempotencyKey = Trim(request.IdempotencyKey), Kind = NormalizeKind(request.Kind),
                SenderInternalSessionId = sender, SenderToken = token, ReplyHandle = reply }, cancellationToken);
        var recipient = sent.RecipientInternalSessionId;
        // El servidor devuelve el cursor ANTES de la entrega, necesario para ReplyHandle sin ID
        // explicito. Fallback conservador para un backend anterior durante despliegues graduales.
        var cursor = sent.RecipientBeforeSeq ?? (id == recipient ? before?.LastSeq ?? 0 : 0);
        if (!request.Wait.ShouldWait)
            return new AgentTurnResult(recipient, before, [], cursor, AgentMessage: sent);
        var output = await WaitAsync(recipient, cursor, request.Wait, onDelta,
            requireProgress: true, cancellationToken);
        return new AgentTurnResult(recipient, output.Session ?? before,
            AgentTranscript.Fold(output.Rows, request.Wait.Stream), output.LastSeq,
            Waited: true, TimedOut: output.TimedOut, WaitingForInput: output.WaitingForInput,
            PendingQuestions: output.PendingQuestions, AgentMessage: sent)
        { HasMore = output.HasMore, ResponseLimitReached = output.ResponseLimitReached };
    }

    public async Task<AgentQuestionsResult> GetQuestionsAsync(
        string internalSessionId, bool includeResolved, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeSessionId(internalSessionId);
        var response = await api.PostAsync<ListAgentQuestionsRq, ListAgentQuestionsRs>(
            $"{Agents}/sessions/questions",
            new ListAgentQuestionsRq { InternalSessionId = sessionId, IncludeResolved = includeResolved },
            cancellationToken);
        var questions = response.Questions ?? [];
        return new AgentQuestionsResult(
            sessionId, questions, questions.Count,
            questions.Any(question => string.Equals(question.State, "pending", StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<AgentQuestionAnswerResult> AnswerQuestionAsync(
        string internalSessionId, string questionRequestId, IReadOnlyList<AgentQuestionAnswerInput>? answers,
        string? idempotencyKey, bool cancel, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeSessionId(internalSessionId);
        var questionId = Trim(questionRequestId)
            ?? throw new ArgumentException("A question id is required.", nameof(questionRequestId));
        var response = await api.PostAsync<AnswerAgentQuestionRq, AnswerAgentQuestionRs>(
            $"{Agents}/sessions/questions/answer",
            new AnswerAgentQuestionRq
            {
                InternalSessionId = sessionId,
                QuestionRequestId = questionId,
                IdempotencyKey = Trim(idempotencyKey),
                Cancel = cancel,
                Answers = (answers ?? []).Select(answer => new AgentQuestionAnswerData
                {
                    QuestionId = answer.QuestionId ?? "",
                    Selected = answer.Selected?.Where(value => !string.IsNullOrWhiteSpace(value)).ToList() ?? [],
                    Text = answer.Text
                }).ToList()
            },
            cancellationToken);
        return MapAnswer(sessionId, questionId, response);
    }

    public async Task<AgentQuestionAnswerResult> CancelQuestionAsync(
        string internalSessionId, string questionRequestId, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeSessionId(internalSessionId);
        var questionId = Trim(questionRequestId)
            ?? throw new ArgumentException("A question id is required.", nameof(questionRequestId));
        var response = await api.PostAsync<CancelAgentQuestionRq, AnswerAgentQuestionRs>(
            $"{Agents}/sessions/questions/cancel",
            new CancelAgentQuestionRq
            {
                InternalSessionId = sessionId,
                QuestionRequestId = questionId,
                IdempotencyKey = Trim(idempotencyKey)
            },
            cancellationToken);
        return MapAnswer(sessionId, questionId, response);
    }

    private static AgentQuestionAnswerResult MapAnswer(string sessionId, string questionId, AnswerAgentQuestionRs response) =>
        new(
            response.Question?.InternalSessionId ?? sessionId,
            response.Question?.QuestionRequestId ?? questionId,
            response.Question?.State ?? "",
            response.Applied,
            response.Replayable,
            response.Code,
            response.Note);

    public async Task<AgentOutputResult> GetOutputAsync(
        AgentOutputRequest request,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sessionId = NormalizeSessionId(request.InternalSessionId);

        if (request.Wait.ShouldWait)
        {
            var waited = await WaitAsync(
                sessionId, request.AfterSeq, request.Wait, onDelta, request.RequireProgress, cancellationToken);
            return new AgentOutputResult(
                sessionId,
                waited.Session,
                AgentTranscript.Fold(waited.Rows, request.Wait.Stream),
                waited.LastSeq,
                waited.Usage,
                Waited: true,
                TimedOut: waited.TimedOut,
                Inactive: waited.Inactive,
                WaitingForInput: waited.WaitingForInput,
                PendingQuestions: waited.PendingQuestions)
            { HasMore = waited.HasMore, ResponseLimitReached = waited.ResponseLimitReached };
        }

        var response = await ReadOutputAsync(sessionId, request.AfterSeq, request.MaxLines, cancellationToken);
        if (response.Session is null)
        {
            // Misma regla que en la espera: sin fila de sesion no hay sesion, y una lectura vacia se
            // leeria como "todavia no ha dicho nada" en vez de como un handle equivocado.
            throw new InvalidOperationException($"Session '{sessionId}' does not exist.");
        }

        var buffer = new AgentOutputBuffer(request.AfterSeq, AgentTranscript.NormalizeStream(request.Stream),
            options.AgentOutputMaxBytes, options.AgentOutputMaxRows);
        buffer.Accept(response.Output ?? []);
        buffer.Advance(response.LastSeq);
        return new AgentOutputResult(
            sessionId,
            response.Session,
            AgentTranscript.Fold(buffer.Rows, request.Stream),
            buffer.Cursor,
            response.UsageSummary,
            WaitingForInput: response.WaitingForInput,
            PendingQuestions: response.PendingQuestions)
        {
            HasMore = buffer.LimitReached || (buffer.Cursor < response.Session.LastSeq && (response.Output?.Count ?? 0) > 0),
            ResponseLimitReached = buffer.LimitReached
        };
    }

    /// <summary>
    /// Pide la parada y confirma brevemente el resultado. El endpoint responde 204 en cuanto acepta
    /// el comando, pero el manager interrumpe y mata el proceso despues, asi que preguntar el estado
    /// acto seguido devuelve el de antes. Se sondea un rato corto y acotado; si no ha cambiado, el
    /// resultado dice el estado real en vez de dar por hecho que ya paro.
    /// </summary>
    public async Task<AgentStopResult> StopAsync(string internalSessionId, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeSessionId(internalSessionId);
        await api.PostAsync<StopSessionRq, object?>(
            $"{Agents}/sessions/stop",
            new StopSessionRq { InternalSessionId = sessionId },
            cancellationToken);

        var deadline = DateTime.UtcNow + StopConfirmation;
        AgentSessionData? session;
        while (true)
        {
            session = await GetSessionAsync(sessionId, cancellationToken);
            if (session is null || StoppedStates.Contains(session.Status) || DateTime.UtcNow >= deadline)
            {
                return new AgentStopResult(sessionId, session);
            }

            await Task.Delay(options.AgentPollInterval, cancellationToken);
        }
    }

    public async Task<AgentModelChangeResult> UpdateModelAsync(
        string internalSessionId, string model, string? thinking, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeSessionId(internalSessionId);
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("A model change needs --model.", nameof(model));
        }

        // El proveedor de una sesion no se puede cambiar, asi que el modelo se resuelve DENTRO del
        // proveedor que ya tiene: pedir --provider aqui solo daria pie a contradecirlo.
        var session = await GetSessionAsync(sessionId, cancellationToken)
            ?? throw new InvalidOperationException($"Session '{sessionId}' does not exist.");

        var catalog = await GetProviderCatalogAsync(cancellationToken);
        var provider = ResolveProvider(catalog, session.Provider);
        var resolved = await ResolveModelAsync(provider, model, cancellationToken)
            ?? throw new InvalidOperationException($"Model '{model}' could not be resolved.");
        var level = ValidateThinking(resolved, thinking);

        var response = await api.PostAsync<UpdateSessionModelRq, UpdateSessionModelRs>(
            $"{Agents}/sessions/model",
            new UpdateSessionModelRq
            {
                InternalSessionId = sessionId,
                LlmTypeID = resolved.LlmTypeID,
                Thinking = level
            },
            cancellationToken);

        return new AgentModelChangeResult(response.Session
            ?? throw new InvalidDataException("OwlAgents.Api returned no session after the model change."));
    }

    public async Task<AgentUsageResult> GetUsageAsync(
        string internalSessionId, long afterId, int limit, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeSessionId(internalSessionId);
        var response = await api.GetAsync<GetSessionUsageRs>(
            $"{Agents}/sessions/{Uri.EscapeDataString(sessionId)}/usage?afterId={afterId}&limit={limit}",
            cancellationToken);

        return new AgentUsageResult(
            sessionId, response.Summary, (response.History ?? []).ToList(), response.LastUsageId);
    }

    /// <summary>Cuota de la cuenta Grok, independiente de las sesiones Pi.</summary>
    public Task<ProviderQuotaResult> GetProviderQuotaAsync(string provider, bool refresh, CancellationToken cancellationToken)
    {
        if (provider is not ("grok" or "grokpi" or "xai"))
            throw new ArgumentException("Only Grok subscription quota is supported.", nameof(provider));
        return api.GetAsync<ProviderQuotaResult>(
            $"{Agents}/providers/quota?provider={provider}&refresh={refresh.ToString().ToLowerInvariant()}", cancellationToken);
    }

    /// <summary>
    /// Cronologia de mutaciones de fichero de la sesion. El endpoint no tiene cursor: devuelve
    /// siempre la cronologia completa, asi que el recorte por <paramref name="afterSeq"/> se hace
    /// aqui con el Seq de cada fila.
    /// </summary>
    public async Task<AgentFileChangesResult> GetFileChangesAsync(
        string internalSessionId, long afterSeq, CancellationToken cancellationToken)
    {
        var sessionId = NormalizeSessionId(internalSessionId);
        var response = await api.PostAsync<GetSessionFileChangesRq, GetSessionFileChangesRs>(
            $"{Agents}/sessions/file-changes",
            new GetSessionFileChangesRq { InternalSessionId = sessionId },
            cancellationToken);

        var changes = (response.Changes ?? [])
            .Where(change => change.Seq > afterSeq)
            .OrderBy(change => change.Seq)
            .ToList();

        var lastSeq = changes.Count > 0 ? changes[^1].Seq : afterSeq;
        return new AgentFileChangesResult(sessionId, changes, changes.Count, lastSeq);
    }

    /// <summary>Estado vivo de una sesion, sin listar todas: la API lo devuelve junto al delta de salida.</summary>
    public async Task<AgentSessionData?> GetSessionAsync(
        string internalSessionId, CancellationToken cancellationToken)
    {
        var response = await ReadOutputAsync(
            NormalizeSessionId(internalSessionId), long.MaxValue, 1, cancellationToken);
        return response.Session;
    }

    private async Task<AgentPoolStartedMember> StartPoolMemberAsync(
        string poolId,
        AgentPoolStartItem item,
        CancellationToken cancellationToken)
    {
        var memberId = Trim(item.MemberId)!;
        try
        {
            var start = await StartAsync(new AgentStartRequest
            {
                Agent = item.Agent,
                SessionConfig = item.SessionConfig,
                Prompt = item.Prompt,
                Destination = new AgentDestination(
                    item.WorkspaceId, item.RelativePath, item.Repo, item.Worktree),
                Thinking = item.Thinking,
                Title = item.Title,
                MachineId = item.MachineId,
                IdempotencyKey = Trim(item.IdempotencyKey) ?? $"{poolId}:{memberId}",
                TaskId = item.TaskId,
                OnConflict = item.OnConflict,
                AgentsGroupId = item.AgentsGroupId,
                ParentInternalSessionId = item.ParentInternalSessionId,
                Role = item.Role, Capabilities = item.Capabilities
            }, cancellationToken: cancellationToken);
            return new AgentPoolStartedMember(
                memberId,
                start,
                new AgentPoolCursor(memberId, start.Session.InternalSessionId, start.LastSeq));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsPoolMemberError(exception))
        {
            return new AgentPoolStartedMember(memberId, Error: exception.Message);
        }
    }

    private async Task<AgentPoolReadyMember> WaitPoolMemberAsync(
        AgentPoolCursor member,
        AgentWaitOptions wait,
        string? stream,
        CancellationToken cancellationToken)
    {
        try
        {
            var output = await GetOutputAsync(new AgentOutputRequest
            {
                InternalSessionId = member.InternalSessionId,
                AfterSeq = member.AfterSeq,
                Stream = stream,
                RequireProgress = true,
                Wait = wait
            }, cancellationToken: cancellationToken);
            return new AgentPoolReadyMember(
                member.MemberId, member.InternalSessionId, output);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsPoolMemberError(exception))
        {
            return new AgentPoolReadyMember(
                member.MemberId, member.InternalSessionId, Error: exception.Message);
        }
    }

    private static bool IsPoolMemberError(Exception exception) =>
        exception is ArgumentException
            or InvalidOperationException
            or FileNotFoundException
            or DirectoryNotFoundException
            or InvalidDataException
            or TimeoutException;

    // ---- resolucion ----

    private async Task<IReadOnlyList<MachineData>> ListMachinesAsync(CancellationToken cancellationToken)
    {
        var response = await api.GetAsync<GetMachinesRs>($"{Agents}/machines", cancellationToken);
        return response.Machines ?? [];
    }

    /// <summary>
    /// La maquina donde corre el agente. Solo hay que escribirla para mandarlo a OTRA maquina: por
    /// defecto es el PC donde se arranca la sesion. Con una sola registrada es esa, y con varias gana
    /// la que lleva el nombre de este host, para que trabajar desde un segundo PC no obligue a
    /// teclear su nombre en cada arranque.
    ///
    /// Cuando nada de eso decide -varias maquinas y ninguna es este host- devuelve <c>null</c> y
    /// resuelve la API, que usa su runtime local. Antes fallaba pidiendo <c>--machine</c>, y ese
    /// error aparecia justo cuando el llamador no tenia forma de saber que nombre poner.
    /// </summary>
    private async Task<string?> ResolveMachineAsync(string? machineId, CancellationToken cancellationToken)
    {
        if (Trim(machineId) is { } explicitId)
        {
            return explicitId;
        }

        var machines = await ListMachinesAsync(cancellationToken);
        var ready = machines.Where(machine => machine.IsOnline && machine.RuntimeAvailable).ToList();
        var candidates = ready.Count > 0 ? ready : [.. machines];

        if (LocalMachine(candidates) is { } local)
        {
            return local.MachineId;
        }

        return candidates.Count == 1 ? candidates[0].MachineId : null;
    }

    /// <summary>La maquina registrada que corresponde a este PC, o <c>null</c> si no esta.</summary>
    private MachineData? LocalMachine(IEnumerable<MachineData> machines)
        => machines.FirstOrDefault(machine =>
            string.Equals(machine.MachineId, host.MachineName, StringComparison.OrdinalIgnoreCase));

    private async Task<IReadOnlyList<AgentProviderTypeData>> GetProviderCatalogAsync(
        CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<GetAgentProvidersRq, GetAgentProvidersRs>(
            $"{Agents}/providers", new GetAgentProvidersRq(), cancellationToken);
        return response.AgentProviders ?? [];
    }

    private async Task<List<LlmTypeData>> GetModelsAsync(
        AgentProviderTypeData provider, CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<GetLlmTypesRq, GetLlmTypesRs>(
            $"{Agents}/llmtypes",
            new GetLlmTypesRq { AgentProviderTypeID = provider.AgentProviderTypeID },
            cancellationToken);

        return (response.LlmTypes ?? [])
            .Where(model => model.AgentProviderTypeID == provider.AgentProviderTypeID)
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<IReadOnlyList<AgentConfigPrompt>> GetAgentPromptsAsync(
        int agentConfigId, CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<GetAgentPromptsRq, GetAgentPromptsRs>(
            $"{AgentConfigs}/prompts/search",
            new GetAgentPromptsRq { AgentID = agentConfigId },
            cancellationToken);

        return [.. (response.Prompts ?? []).Select(prompt => new AgentConfigPrompt(
            prompt.AgentPromptID, prompt.PromptID, prompt.PromptName))];
    }

    private static IReadOnlyList<string> ThinkingLevels(string? thinkingOptions) =>
        (thinkingOptions ?? "").Split(
            ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Resuelve la configuracion de <c>owl.Agent</c> con la que se arranca. Acepta el
    /// <c>AgentConfigID</c> numerico antes que el nombre porque <c>owl.Agent.Name</c> no es unico:
    /// con dos homonimos, el id es la unica forma de nombrar uno concreto.
    /// Una configuracion cuyo modelo falte del catalogo se rechaza aqui, no mas abajo: es la unica
    /// forma de que el fallo diga "arregla la configuracion" en vez de dejar elegir otro modelo.
    /// </summary>
    internal static AgentConfigInfo ResolveAgent(
        IReadOnlyList<AgentConfigInfo> catalog, string? agent)
    {
        var value = Trim(agent);
        if (value is null)
        {
            throw new ArgumentException(
                "--agent is required when no session config supplies one. " +
                $"Available: {DescribeAgents(catalog)}.");
        }

        AgentConfigInfo? match;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var configId))
        {
            match = catalog.FirstOrDefault(entry => entry.AgentConfigID == configId)
                ?? throw new ArgumentException(
                    $"AgentConfigID {configId} is not a stored agent configuration. " +
                    $"Available: {DescribeAgents(catalog)}.");
        }
        else
        {
            var exact = catalog
                .Where(entry => string.Equals(entry.Name, value, StringComparison.Ordinal))
                .ToList();
            var matches = exact.Count > 0
                ? exact
                : [.. catalog.Where(entry =>
                    string.Equals(entry.Name, value, StringComparison.OrdinalIgnoreCase))];

            match = matches.Count switch
            {
                1 => matches[0],
                0 => throw new ArgumentException(
                    $"Unknown agent '{value}'. Available: {DescribeAgents(catalog)}."),
                _ => throw new ArgumentException(
                    $"Agent '{value}' is ambiguous: {DescribeAgents(matches)}. " +
                    "Use the agentConfigID instead.")
            };
        }

        if (string.IsNullOrWhiteSpace(match.Provider))
        {
            throw new InvalidOperationException(
                $"Agent '{match.Name}' (#{match.AgentConfigID}) points at LlmTypeID {match.LlmTypeID}, " +
                "which is not in the owl.LlmType catalog, so there is no provider or model to start " +
                "it with. Fix the configuration instead of picking another model. If OwlAgents.Api " +
                "is older than this MCP it does not return providerKey yet and every agent looks " +
                "like this: update the API.");
        }

        return match;
    }

    /// <summary>
    /// El preset que pide el llamador, por <c>AgentSessionConfigID</c> o por nombre. Mismo criterio
    /// que <see cref="ResolveAgent"/>: un nombre repetido no se adivina, se pide el id.
    /// </summary>
    internal static AgentSessionConfigInfo ResolveSessionConfig(
        IReadOnlyList<AgentSessionConfigInfo> catalog, string sessionConfig)
    {
        if (int.TryParse(sessionConfig, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return catalog.FirstOrDefault(entry => entry.AgentSessionConfigID == id)
                ?? throw new ArgumentException(
                    $"AgentSessionConfigID {id} is not a stored session config. " +
                    $"Available: {DescribeSessionConfigs(catalog)}.");
        }

        var exact = catalog
            .Where(entry => string.Equals(entry.Name, sessionConfig, StringComparison.Ordinal))
            .ToList();
        var matches = exact.Count > 0
            ? exact
            : [.. catalog.Where(entry =>
                string.Equals(entry.Name, sessionConfig, StringComparison.OrdinalIgnoreCase))];

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ArgumentException(
                $"Unknown session config '{sessionConfig}'. " +
                $"Available: {DescribeSessionConfigs(catalog)}."),
            _ => throw new ArgumentException(
                $"Session config '{sessionConfig}' is ambiguous: {DescribeSessionConfigs(matches)}. " +
                "Use the agentSessionConfigID instead.")
        };
    }

    /// <summary>
    /// El texto con el que arranca la sesion. Sin preset es el del llamador tal cual; con preset la
    /// plantilla de <c>owl.Prompt</c> va delante y el texto del llamador detras, separados por una
    /// linea en blanco: la plantilla dice como trabajar y la llamada dice que hacer.
    /// </summary>
    private async Task<string> ComposePromptAsync(
        AgentSessionConfigInfo? preset, string? prompt, CancellationToken cancellationToken)
    {
        var caller = Trim(prompt);
        var template = preset?.PromptID is int promptId
            ? Trim(await GetPromptTextAsync(promptId, cancellationToken))
            : null;

        if (template is null)
        {
            return caller ?? throw new ArgumentException(preset is null
                ? "A session needs a prompt."
                : $"Session config '{preset.Name}' (#{preset.AgentSessionConfigID}) carries no prompt " +
                  "text, so the call has to pass prompt.");
        }

        return caller is null ? template : $"{template}\n\n{caller}";
    }

    /// <summary>
    /// El texto de un prompt de la biblioteca. <c>prompts/search</c> no filtra por id, asi que se
    /// pide el catalogo y se elige la fila: es una llamada mas, y solo al arrancar con preset.
    /// </summary>
    private async Task<string?> GetPromptTextAsync(int promptId, CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<GetPromptsRq, GetPromptsRs>(
            $"{Agents}/prompts/search", new GetPromptsRq(), cancellationToken);

        return (response.Prompts ?? [])
            .FirstOrDefault(prompt => prompt.PromptID == promptId)?.Value;
    }

    /// <summary>
    /// Las etiquetas del preset que viajan en la metadata de la sesion. La API no las interpreta:
    /// sirven para saber despues con que preset se arranco y si la sesion es de la parte the issue tracker.
    /// </summary>
    private static Dictionary<string, string>? DescribePreset(AgentSessionConfigInfo? preset)
    {
        if (preset is null)
        {
            return null;
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sessionConfigId"] = preset.AgentSessionConfigID.ToString(CultureInfo.InvariantCulture),
            ["sessionConfigName"] = preset.Name,
            ["isDevSession"] = preset.IsDevSession ? "true" : "false"
        };

        if (preset.TicketStatus is { Length: > 0 } status)
        {
            metadata["ticketStatus"] = status;
        }

        return metadata;
    }

    private static string DescribeSessionConfigs(IEnumerable<AgentSessionConfigInfo> configs)
        => Join(configs.Select(entry => $"{entry.Name} (#{entry.AgentSessionConfigID})"));

    /// <summary>
    /// Nivel con el que arranca la sesion: el explicito, si no el del agente, y si no <c>high</c>.
    /// Nunca devuelve null y nunca sustituye en silencio: si el nivel efectivo no esta entre los del
    /// modelo del agente, falla diciendo cuales si lo estan.
    /// </summary>
    internal static string ResolveThinking(AgentConfigInfo agent, string? requested)
    {
        var explicitLevel = Trim(requested);
        var value = explicitLevel ?? Trim(agent.DefaultThinking) ?? DefaultThinking;

        // Un modelo que no declara niveles no se valida aqui: decide el backend contra las
        // capacidades del proveedor, que es lo mismo que hacia ValidateThinking.
        if (agent.ThinkingOptions.Count == 0)
        {
            return value;
        }

        var allowed = agent.ThinkingOptions.FirstOrDefault(level =>
            string.Equals(level, value, StringComparison.OrdinalIgnoreCase));
        if (allowed is not null)
        {
            return allowed;
        }

        var inherited = explicitLevel is null
            ? " That level is the agent's default, not a value you passed: pass thinking explicitly " +
              "or fix the agent's defaultThinking."
            : "";

        throw new ArgumentException(
            $"Thinking '{value}' is not allowed for agent '{agent.Name}' (model '{agent.LlmTypeName}'). " +
            $"Allowed: {Join(agent.ThinkingOptions)}.{inherited}");
    }

    private static string DescribeAgents(IEnumerable<AgentConfigInfo> agents)
        => Join(agents.Select(entry => $"{entry.Name} (#{entry.AgentConfigID})"));

    internal static AgentProviderTypeData ResolveProvider(
        IReadOnlyList<AgentProviderTypeData> catalog, string? provider)
    {
        var value = Trim(provider);
        if (value is null)
        {
            throw new ArgumentException(
                $"--provider is required. Available: {Join(catalog.Select(entry => entry.ProviderKey))}.");
        }

        var match = catalog.FirstOrDefault(entry =>
                        string.Equals(entry.ProviderKey, value, StringComparison.OrdinalIgnoreCase))
                    ?? catalog.FirstOrDefault(entry =>
                        string.Equals(entry.Name, value, StringComparison.OrdinalIgnoreCase));

        return match ?? throw new ArgumentException(
            $"Unknown provider '{value}'. Available: {Join(catalog.Select(entry => entry.ProviderKey))}.");
    }

    /// <summary>
    /// Resuelve <c>--model</c> DENTRO del proveedor. El nombre suelto no basta a nivel global:
    /// <c>grok-4.6</c> existe como modelo nativo de grok y tambien como <c>xai/grok-4.6</c> y
    /// <c>opencode/grok-4.6</c> bajo pi.
    /// </summary>
    private async Task<LlmTypeData?> ResolveModelAsync(
        AgentProviderTypeData provider, string? model, CancellationToken cancellationToken)
    {
        var value = Trim(model);
        if (value is null)
        {
            return null;
        }

        var models = await GetModelsAsync(provider, cancellationToken);

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return models.FirstOrDefault(entry => entry.LlmTypeID == id)
                ?? throw new ArgumentException(
                    $"LlmTypeID {id} does not belong to provider '{provider.ProviderKey}'. " +
                    $"Available: {Join(models.Select(entry => Describe(entry)))}.");
        }

        var matches = models
            .Where(entry => string.Equals(entry.ModelId, value, StringComparison.Ordinal)
                            || string.Equals(entry.Name, value, StringComparison.Ordinal))
            .ToList();

        if (matches.Count == 0)
        {
            matches = models
                .Where(entry => string.Equals(entry.ModelId, value, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(entry.Name, value, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ArgumentException(
                $"Unknown model '{value}' for provider '{provider.ProviderKey}'. " +
                $"Available: {Join(models.Select(entry => Describe(entry)))}."),
            _ => throw new ArgumentException(
                $"Model '{value}' is ambiguous for provider '{provider.ProviderKey}': " +
                $"{Join(matches.Select(entry => Describe(entry)))}. Use the LlmTypeID instead.")
        };
    }

    /// <summary>
    /// Comprueba el nivel contra <c>LlmType.ThinkingOptions</c> del modelo. El backend valida
    /// tambien; esto solo evita gastar un cambio de modelo para descubrir que grok no acepta
    /// <c>xhigh</c>. Lo usa el cambio de modelo en vivo, donde el nivel se valida contra un modelo
    /// que no viene de ninguna configuracion de <c>owl.Agent</c>; el arranque usa
    /// <see cref="ResolveThinking"/>. El modelo es obligatorio a proposito: un nivel sin modelo
    /// contra el que validarlo era el agujero que dejaba arrancar sesiones a ciegas.
    /// </summary>
    internal static string? ValidateThinking(LlmTypeData model, string? thinking)
    {
        var value = Trim(thinking);
        if (value is null)
        {
            return null;
        }

        var allowed = (model.ThinkingOptions ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (allowed.Length == 0)
        {
            // Modelo sin niveles declarados: no hay nada contra lo que validar, decide el backend.
            return value;
        }

        var match = allowed.FirstOrDefault(level =>
            string.Equals(level, value, StringComparison.OrdinalIgnoreCase));

        return match ?? throw new ArgumentException(
            $"Thinking '{value}' is not allowed for model '{model.Name}'. Allowed: {Join(allowed)}.");
    }

    internal static void ValidateDestination(AgentDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.IsWorkspace && destination.IsRawPath)
        {
            throw new ArgumentException(
                "--workspace and --repo/--worktree are two different ways of saying where the agent runs; pass only one.");
        }

        if (!destination.IsWorkspace && !destination.IsRawPath)
        {
            throw new ArgumentException(
                "A session needs a destination: --workspace <id> [--path <relative>] or --repo <path>.");
        }

        if (!destination.IsWorkspace && !string.IsNullOrWhiteSpace(destination.RelativePath))
        {
            throw new ArgumentException("--path belongs to --workspace; with --repo pass the full path.");
        }
    }

    internal static string? NormalizeKind(string? kind)
    {
        var value = Trim(kind);
        if (value is null)
        {
            return null;
        }

        return value.ToLowerInvariant() switch
        {
            "auto" => "auto",
            "turn" => "turn",
            "steer" => "steer",
            "followup" => "followUp",
            _ => throw new ArgumentException(
                $"Unknown kind '{value}'. Expected: auto, turn, steer, followUp.")
        };
    }

    internal static string NormalizeConflictPolicy(string? onConflict, string? taskId)
    {
        var value = Trim(onConflict);
        if (taskId is null)
        {
            if (value is not null)
            {
                throw new ArgumentException("onConflict requires taskId.");
            }

            return "reject";
        }

        return (value ?? "reject").ToLowerInvariant() switch
        {
            "reject" => "reject",
            "resume" => "resume",
            "replace" => "replace",
            _ => throw new ArgumentException(
                $"Unknown onConflict policy '{value}'. Expected: reject, resume, replace.")
        };
    }

    internal static string NormalizeSessionId(string? internalSessionId)
    {
        var value = Trim(internalSessionId)
            ?? throw new ArgumentException("--session <internalSessionId> is required.");

        return value;
    }

    private static string Describe(LlmTypeData model) =>
        $"{model.Name} (#{model.LlmTypeID.ToString(CultureInfo.InvariantCulture)})";

    private static string Join(IEnumerable<string> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? "(none)" : string.Join(", ", list);
    }

    private static string? Trim(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
