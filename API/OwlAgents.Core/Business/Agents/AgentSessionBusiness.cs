using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Lookups;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Validators;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Agents.Todos;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Business.Agents;

// Orquesta las sesiones de agente: fuente de verdad del estado (persistido), idempotencia y enrutado
// de comandos al runtime (IAgentCommandSender). Cara cliente (Start/Send/Stop/Get*) y cara runtime
// (On*Async). La transaccion empieza aqui (regla DEMO). Fase 1: mono-usuario LAN => OwnerUserId fijo.
//
// El motor NO conoce el dominio del host: lo que dependia de Tickets vive en TicketSessionLauncher y
// lo que reacciona a los cambios de estado (plan, push) entra por IAgentSessionObserver.
public sealed partial class AgentSessionBusiness
{
    // Propietario cuando no hay API key (modo mono-usuario LAN historico). Con API keys el propietario
    // lo trae IAgentCallerContext desde owl.AgentApiClient.
    public const string DefaultOwner = SingleUserAgentCallerContext.DefaultOwner;

    // Fallback ultimo de ids de thinking: solo se usa si ni el LlmType (migs. 013/016) ni el proveedor
    // declaran lista. La lista por MODELO manda, luego la del proveedor (IAgentProvider.Capabilities).
    private static readonly string[] ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "ultracode"];

    private readonly IAgentDbConnectionFactory _factory;
    private readonly MachineDatabase _machines;
    private readonly AgentSessionDatabase _sessions;
    private readonly AgentSessionAuxDatabase _aux;
    private readonly AgentWorkspaceDatabase _workspaces;
    private readonly AgentApiClientDatabase _apiClients;
    private readonly LookupDatabase _lookups;
    private readonly IAgentCommandSender _sender;
    private readonly ILocalAgentRuntime _runtime;
    private readonly IAgentProviderRegistry _providers;
    private readonly IAgentCallerContext _caller;
    private readonly IReadOnlyList<IAgentSessionObserver> _observers;
    private readonly AgentRuntimeOptions _options;
    private readonly ILogger<AgentSessionBusiness> _logger;
    private readonly IAgentQuestionCoordinator? _questions;
    private readonly IAgentSessionChangeFeed? _changes;
    // Grupos y mensajes entre agentes (mig. 118). Opcionales para no romper a quien construye el
    // Business a mano: sin credenciales ni limitador del contenedor se usan instancias locales.
    private readonly AgentsGroupDatabase _groups;
    private readonly AgentSessionCredentials? _credentials;
    private readonly AgentMessageRateLimiter _messageLimiter;
    private readonly AgentSessionTodoDatabase _todos;
    private readonly AgentOutputSignal _outputSignal;
    private readonly AgentSessionOutputReader _outputReader;

    public AgentSessionBusiness(IAgentDbConnectionFactory factory, MachineDatabase machines,
        AgentSessionDatabase sessions, AgentSessionAuxDatabase aux, AgentWorkspaceDatabase workspaces,
        AgentApiClientDatabase apiClients, LookupDatabase lookups,
        IAgentCommandSender sender, ILocalAgentRuntime runtime,
        IAgentProviderRegistry providers, IAgentCallerContext caller,
        IEnumerable<IAgentSessionObserver> observers,
        IOptions<AgentRuntimeOptions> options, ILogger<AgentSessionBusiness> logger,
        IAgentQuestionCoordinator? questions = null, IAgentSessionChangeFeed? changes = null,
        AgentsGroupDatabase? groups = null, AgentSessionCredentials? credentials = null,
        AgentMessageRateLimiter? messageLimiter = null, AgentSessionTodoDatabase? todos = null,
        AgentOutputSignal? outputSignal = null, AgentSessionOutputReader? outputReader = null)
    {
        _todos = todos ?? new AgentSessionTodoDatabase();
        _outputSignal = outputSignal ?? AgentOutputSignal.Shared;
        _outputReader = outputReader ?? new AgentSessionOutputReader(factory, sessions, aux, caller, questions);
        _groups = groups ?? new AgentsGroupDatabase();
        _credentials = credentials;
        _messageLimiter = messageLimiter ?? new AgentMessageRateLimiter();
        _factory = factory;
        _machines = machines;
        _sessions = sessions;
        _aux = aux;
        _workspaces = workspaces;
        _apiClients = apiClients;
        _lookups = lookups;
        _sender = sender;
        _runtime = runtime;
        _providers = providers;
        _caller = caller;
        _observers = observers.ToList();
        _options = options.Value;
        _logger = logger;
        _questions = questions;
        _changes = changes;
    }

    // Propietario efectivo de la llamada en curso (API key o mono-usuario).
    private string CurrentOwner => _caller.OwnerUserId;

    public AgentOutputSignal.Subscription SubscribeToOutput(string internalSessionId)
        => _outputSignal.Subscribe(internalSessionId);

    /// <summary>
    /// La maquina donde corre la sesion. Solo hace falta escribirla para mandar el agente a OTRA
    /// maquina: sin ella se usa la de aqui, que es donde se esta arrancando. El runtime local es la
    /// respuesta buena aunque haya mas maquinas registradas, porque es este host el que tiene los CLI
    /// y las credenciales; con el runtime apagado se acepta la unica maquina viva que quede, y solo
    /// si tampoco hay una sola candidata se pide elegir.
    /// </summary>
    private async Task<string> ResolveMachineAsync(string? requested, CancellationToken ct)
    {
        if (Trimmed(requested) is { } explicitId)
        {
            if (_options.LocalOnly && !string.Equals(explicitId, _runtime.MachineId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Este servidor ejecuta agentes solo en la maquina local.");
            return explicitId;
        }

        if (_runtime.Enabled && !string.IsNullOrWhiteSpace(_runtime.MachineId))
        {
            return _runtime.MachineId;
        }

        await using var conn = await _factory.OpenAsync(ct);
        var machines = await _machines.ListAsync(conn, CurrentOwner, ct);
        var ready = machines.Where(machine => machine.IsOnline && machine.RuntimeAvailable).ToList();
        var candidates = ready.Count > 0 ? ready : machines.ToList();

        return candidates.Count switch
        {
            1 => candidates[0].MachineId,
            0 => throw new AgentException(AgentErrorCodes.MachineOffline,
                "No hay ninguna maquina de agentes registrada. Comprueba Agents:LocalRuntimeEnabled."),
            _ => throw new InvalidOperationException(
                "MachineId es obligatorio cuando hay varias maquinas y el runtime local esta apagado: " +
                string.Join(", ", candidates.Select(machine => machine.MachineId)) + ".")
        };
    }

    private bool IsOwned(AgentSessionData session)
        => string.Equals(session.OwnerUserId, CurrentOwner, StringComparison.OrdinalIgnoreCase);

    // Una sesion de otro propietario se responde como INEXISTENTE: distinguirla filtraria que existe.
    private AgentSessionData EnsureOwned(AgentSessionData? session)
        => session is not null && IsOwned(session)
            ? session
            : throw new AgentException(AgentErrorCodes.SessionNotFound, "La sesion no existe.");

    // ============================ cara cliente ============================

    // El vinculo con el dominio del consumidor viaja en ExternalRefType/ExternalRefId + Metadata: el
    // servidor de agentes no conoce Tickets ni consulta sus tablas.
    public async Task<StartSessionRs> StartSessionAsync(StartSessionRq rq, CancellationToken ct = default)
    {
        var machineId = await ResolveMachineAsync(rq.MachineId, ct);
        var repo = (rq.Repo ?? "").Trim();
        var prompt = (rq.Prompt ?? "").Trim();
        var input = AgentRichInput.Normalize(rq.Input, prompt).ToList();
        ValidateInput(input);
        if (prompt.Length == 0)
            prompt = string.Join("\n", input.Where(x => string.Equals(x.Type, "text", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Text).Where(x => !string.IsNullOrWhiteSpace(x))!);
        var worktree = string.IsNullOrWhiteSpace(rq.Worktree) ? null : rq.Worktree.Trim();
        var requestedProvider = string.IsNullOrWhiteSpace(rq.Provider) ? null : rq.Provider.Trim();
        var thinking = string.IsNullOrWhiteSpace(rq.Thinking) ? null : rq.Thinking.Trim().ToLowerInvariant();

        var nativeModel = Trimmed(rq.Model);
        if (nativeModel is { Length: > 200 } || nativeModel?.Any(char.IsControl) == true)
            throw new InvalidOperationException("Model no es valido.");
        if (rq.LlmTypeID is null && nativeModel is not null)
        {
            await using var catalogConnection = await _factory.OpenAsync(ct);
            var models = await _lookups.ListLlmTypesAsync(catalogConnection, null, ct);
            rq.LlmTypeID = models.FirstOrDefault(m => m.ModelId == nativeModel &&
                m.ProviderKey.Equals(requestedProvider ?? _options.DefaultProvider, StringComparison.OrdinalIgnoreCase))?.LlmTypeID;
        }
        BaseTypes.Entities.Lookup.LlmTypeData? llm = null;
        if (rq.LlmTypeID is int llmTypeId)
        {
            await using var conn = await _factory.OpenAsync(ct);
            llm = await _lookups.GetLlmTypeByIdAsync(conn, llmTypeId, ct)
                ?? throw new InvalidOperationException($"El modelo {llmTypeId} no existe.");

            if (requestedProvider is not null &&
                !string.Equals(requestedProvider, llm.ProviderKey, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"El modelo {llm.Name} no pertenece al proveedor '{requestedProvider}'.");

            if (nativeModel is not null && nativeModel != llm.ModelId)
                throw new InvalidOperationException("Model no coincide con LlmTypeID.");
            var allowedThinking = ResolveAllowedThinking(llm.ProviderKey, llm);
            if (thinking is not null && !allowedThinking.Contains(thinking, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Nivel de thinking no valido para {llm.Name}: '{thinking}'.");
        }

        var provider = llm?.ProviderKey ?? requestedProvider ?? _options.DefaultProvider;

        if (input.Count == 0) throw new InvalidOperationException("Prompt o Input es obligatorio.");
        if (_options.AllowedProviders.Length > 0 &&
            !_options.AllowedProviders.Contains(provider, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Provider no permitido: '{provider}'.");
        // Fallo temprano: sin proveedor registrado la sesion se crearia para morir en el runtime.
        if (_providers.Find(provider) is null)
            throw new InvalidOperationException($"Provider sin integracion directa: '{provider}'.");

        // Workspace (mig. 026): acota DONDE puede correr el agente. Si viene, manda sobre Repo.
        var workspace = await ResolveWorkspaceAsync(rq, provider, ct);
        if (workspace is not null)
        {
            repo = AgentWorkspaceResolver.Resolve(workspace.RootPath, rq.RelativePath)
                ?? throw new InvalidOperationException(
                    $"RelativePath '{rq.RelativePath}' se sale del workspace '{workspace.WorkspaceId}'.");
            // Worktree es una ruta libre: dentro de un workspace su sustituto es RelativePath.
            if (worktree is not null)
                throw new InvalidOperationException(
                    "Worktree no se admite con WorkspaceId; use RelativePath.");
        }
        else if (!_options.AllowRawPaths)
        {
            throw new InvalidOperationException(
                "WorkspaceId es obligatorio: las rutas libres estan deshabilitadas (Agents:AllowRawPaths=false).");
        }

        if (repo.Length == 0) throw new InvalidOperationException("Repo o WorkspaceId es obligatorio.");

        if (!_sender.IsMachineOnline(machineId))
            throw new InvalidOperationException($"La maquina '{machineId}' no esta conectada.");

        var session = new AgentSessionData
        {
            InternalSessionId = Guid.NewGuid().ToString("N"),
            MachineId = machineId,
            OwnerUserId = CurrentOwner,
            IdempotencyKey = ResolveIdempotencyKey(rq.IdempotencyKey),
            ExternalSessionId = null,
            Provider = provider,
            Repo = repo,
            Worktree = worktree,
            WorkspaceId = workspace?.WorkspaceId,
            Prompt = prompt,
            Status = SessionStatus.Queued,
            LastSeq = 0,
            CreatedAt = DateTime.UtcNow,
            LlmTypeID = llm?.LlmTypeID,
            PromptID = rq.PromptID,
            Thinking = thinking,
            ExternalRefType = Trimmed(rq.ExternalRefType),
            ExternalRefId = Trimmed(rq.ExternalRefId),
            Metadata = SerializeMetadata(rq.Metadata),
            Title = Trimmed(rq.Title),
            // Cooperacion (mig. 118): el grupo efectivo lo resuelve CreateAndDispatchAsync bajo el
            // applock del propietario (herencia del padre, ciclos y profundidad).
            AgentsGroupID = rq.AgentsGroupID,
            ParentInternalSessionId = Trimmed(rq.ParentInternalSessionId),
            AgentRole = AgentGroupRules.NormalizeRole(rq.AgentRole),
            AgentCapabilities = AgentGroupRules.NormalizeCapabilities(rq.AgentCapabilities)
        };
        if (session.ParentInternalSessionId is { Length: > 50 })
            throw new InvalidOperationException("ParentInternalSessionId no es valido.");
        return await CreateAndDispatchAsync(session, input,
            model: string.IsNullOrWhiteSpace(llm?.ModelId) ? nativeModel : llm.ModelId, ct);
    }

    // Valida el workspace pedido: existe, esta habilitado, admite el proveedor y tiene cupo libre.
    // null = el cliente no pidio workspace (camino legacy de ruta libre).
    private async Task<AgentWorkspaceData?> ResolveWorkspaceAsync(StartSessionRq rq, string provider,
        CancellationToken ct)
    {
        var workspaceId = Trimmed(rq.WorkspaceId);
        if (workspaceId is null)
        {
            if (!string.IsNullOrWhiteSpace(rq.RelativePath))
                throw new InvalidOperationException("RelativePath requiere WorkspaceId.");
            return null;
        }

        await using var conn = await _factory.OpenAsync(ct);
        var workspace = await _workspaces.GetByIdAsync(conn, workspaceId, ct)
            ?? throw new InvalidOperationException($"El workspace '{workspaceId}' no existe.");
        if (!workspace.IsEnabled)
            throw new InvalidOperationException($"El workspace '{workspaceId}' esta deshabilitado.");

        if (!string.IsNullOrWhiteSpace(workspace.AllowedProviders))
        {
            var allowed = workspace.AllowedProviders.Split(',',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!allowed.Contains(provider, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"El workspace '{workspaceId}' no admite el proveedor '{provider}'.");
        }

        if (workspace.MaxConcurrentSessions > 0 && !DbDialect.IsPostgres(conn))
        {
            var active = await _workspaces.CountActiveAsync(conn, workspaceId, ct);
            if (active >= workspace.MaxConcurrentSessions)
                throw new InvalidOperationException(
                    $"El workspace '{workspaceId}' ya tiene {active} sesiones activas (maximo {workspace.MaxConcurrentSessions}).");
        }

        return workspace;
    }

    /// <summary>
    /// Sesiones NATIVAS del host que OwlCore aun no gobierna (hoy solo las publica Codex via
    /// thread/list). Superficie agnostica: el cliente no habla el protocolo del proveedor.
    /// </summary>
    public async Task<GetNativeAgentSessionsRs> GetNativeSessionsAsync(string? providerKey, int limit,
        CancellationToken ct = default)
    {
        // Native stores have no owner; only the trusted single-user host may browse them.
        if (!AgentNativeSessionAccess.IsAllowed(_caller, _options))
            return new GetNativeAgentSessionsRs();

        var browsers = _providers.Providers
            .Where(provider => provider.Capabilities.SupportsSessionListing &&
                               provider is IAgentNativeSessionBrowser)
            .Where(provider => providerKey is null ||
                               string.Equals(provider.Key, providerKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var rs = new GetNativeAgentSessionsRs { Providers = browsers.Select(p => p.Key).ToList() };
        if (browsers.Count == 0) return rs;

        var batches = new List<(string Provider, IReadOnlyList<NativeAgentSessionData> Sessions)>();
        foreach (var provider in browsers)
        {
            var native = await ((IAgentNativeSessionBrowser)provider)
                .ListNativeSessionsAsync(Math.Clamp(limit, 1, 100), ct);
            if (native.Count > 0) batches.Add((provider.Key, native));
        }
        if (batches.Count == 0) return rs;

        await using var conn = await _factory.OpenAsync(ct);
        foreach (var batch in batches)
        {
            var states = await _sessions.ResolveNativeSessionsAsync(conn, batch.Provider,
                batch.Sessions.Select(item => item.ExternalSessionId).ToList(), CurrentOwner, ct);
            for (var i = 0; i < batch.Sessions.Count; i++)
            {
                if (states[i].Foreign) continue;
                var item = batch.Sessions[i];
                item.Imported = states[i].Imported;
                rs.Sessions.Add(item);
            }
        }

        rs.Sessions = rs.Sessions.OrderByDescending(session => session.UpdatedAt).ToList();
        return rs;
    }

    /// <summary>
    /// Adopta una sesion nativa como owl.AgentSession: a partir de ahi se gobierna con la API generica
    /// (send/stop/output/file-changes). Idempotente por (maquina, ExternalSessionId).
    /// </summary>
    public async Task<ImportAgentSessionRs> ImportSessionAsync(ImportAgentSessionRq rq,
        CancellationToken ct = default)
    {
        if (!AgentNativeSessionAccess.IsAllowed(_caller, _options))
            throw new AgentException(AgentErrorCodes.Validation,
                "La importacion de sesiones nativas solo esta disponible en el host local.");

        var providerKey = (rq.Provider ?? "").Trim();
        var externalId = (rq.ExternalSessionId ?? "").Trim();
        if (externalId.Length == 0) throw new InvalidOperationException("ExternalSessionId es obligatorio.");
        // La importacion es del host local por definicion, asi que su maquina es la de aqui.
        var machineId = await ResolveMachineAsync(rq.MachineId, ct);

        var provider = _providers.Resolve(providerKey);
        if (provider is not IAgentNativeSessionBrowser browser)
            throw new AgentException(AgentErrorCodes.ProviderNotSupported,
                $"El proveedor '{provider.Key}' no permite importar sesiones nativas.");

        await using var conn = await _factory.OpenAsync(ct);
        if (await _sessions.IsNativeSessionOwnedByAnotherAsync(conn, provider.Key, externalId, CurrentOwner, ct))
            throw new AgentException(AgentErrorCodes.SessionNotFound, "Sesion no encontrada.");
        var existingId = await _sessions.ResolveInternalIdByExternalSessionAsync(conn, machineId, externalId, ct)
            ?? await _sessions.ResolveInternalIdByExternalSessionAsync(conn, machineId: null, externalId, ct);
        if (existingId is not null)
        {
            var existing = EnsureOwned(await _sessions.GetByInternalIdAsync(conn, existingId, ct));
            return new ImportAgentSessionRs { Session = existing, Created = false };
        }

        // Deja la sesion cargada en el proveedor antes de registrarla. Codex trata el writer activo
        // como ya cargada. Si el transcript no se puede leer, NO se crea fila: un import vacio
        // corrompe Recientes ("Sesion Codex" sin mensajes).
        await browser.AdoptNativeSessionAsync(externalId, ct);

        var native = (await browser.ListNativeSessionsAsync(100, ct))
            .FirstOrDefault(item => string.Equals(item.ExternalSessionId, externalId, StringComparison.Ordinal));
        var repo = Trimmed(rq.Repo) ?? Trimmed(native?.Cwd)
            ?? throw new InvalidOperationException("No se pudo determinar la ruta de la sesion importada; envie Repo.");
        var transcript = await browser.ReadNativeTranscriptAsync(externalId, ct);
        var title = Trimmed(rq.Title) ?? Trimmed(native?.Title) ?? FirstLine(native?.Preview);
        var prompt = FirstUserText(transcript) ?? title ?? "";

        var session = new AgentSessionData
        {
            InternalSessionId = Guid.NewGuid().ToString("N"),
            MachineId = machineId,
            OwnerUserId = CurrentOwner,
            IdempotencyKey = $"import:{provider.Key}:{externalId}",
            ExternalSessionId = externalId,
            Provider = provider.Key,
            Repo = repo,
            Prompt = prompt,
            // Importada = viva pero sin turno: el siguiente send la continua.
            Status = SessionStatus.Idle,
            StatusReason = "importada",
            LastSeq = 0,
            CreatedAt = DateTime.UtcNow,
            StartedAt = DateTime.UtcNow,
            Title = title,
            ExternalRefType = Trimmed(rq.ExternalRefType),
            ExternalRefId = Trimmed(rq.ExternalRefId)
        };

        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _sessions.InsertAsync(conn, tx, session, ct);
            var ordinal = 0;
            foreach (var item in transcript.Take(1000))
            {
                var currentOrdinal = ordinal++;
                var source = string.IsNullOrWhiteSpace(item.SourceId)
                    ? $"{currentOrdinal}"
                    : item.SourceId.Trim();
                await _sessions.AppendOutputAsync(conn, tx, session.InternalSessionId,
                    $"native:{provider.Key}:{HashToken(externalId + ":" + source)}",
                    string.IsNullOrWhiteSpace(item.Role) ? "agent" : item.Role.Trim().ToLowerInvariant(),
                    item.Text ?? "", item.Ts ?? session.CreatedAt.AddTicks(currentOrdinal), ct,
                    messageId: $"native:{HashToken(source)}", phase: "final", detail: item.Detail);
            }
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        _changes?.Publish(session, previousStatus: null);
        return new ImportAgentSessionRs { Session = session, Created = true };
    }

    private static string ResolveIdempotencyKey(string? requested)
        => string.IsNullOrWhiteSpace(requested) ? Guid.NewGuid().ToString("N") : requested.Trim();

    // Ids de thinking validos: manda la lista del MODELO (owl.LlmType.ThinkingOptions, migs. 013/016);
    // si esta vacia, la del proveedor; y si tampoco hay, la union historica.
    private IReadOnlyList<string> ResolveAllowedThinking(string provider,
        BaseTypes.Entities.Lookup.LlmTypeData? llm)
    {
        if (!string.IsNullOrWhiteSpace(llm?.ThinkingOptions))
            return llm.ThinkingOptions.Split(',',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var capabilities = _providers.Find(provider)?.Capabilities;
        return capabilities is not null && capabilities.ThinkingLevels.Count > 0
            ? capabilities.ThinkingLevels
            : ThinkingLevels;
    }

    // Nucleo comun de creacion: idempotencia + INSERT (transaccion) + comando StartSession al bridge.
    private async Task<StartSessionRs> CreateAndDispatchAsync(AgentSessionData session, IReadOnlyList<AgentInputItemData> input, string? model,
        CancellationToken ct)
    {
        var persistedInput = input.ToList();
        AgentsGroupData? group = null;
        await using var conn = await _factory.OpenAsync(ct);
        // Rol o capacidades sueltos tambien son columnas de la mig. 118: sin ella, error claro.
        if (HasCooperation(session) && !await AgentGroupSchema.IsAvailableAsync(conn, null, ct))
            throw AgentsGroupBusiness.Unavailable();
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var existing = await _sessions.GetByIdempotencyKeyAsync(conn, tx, session.OwnerUserId,
                session.IdempotencyKey, ct);
            if (existing is not null)
            {
                await tx.CommitAsync(ct);
                // Replay idempotente: no se relanza; devolvemos la sesion ya creada. Es lo que evita
                // que un coordinador que reintenta tras un timeout arranque un segundo agente.
                return new StartSessionRs { Session = existing };
            }

            group = await AgentsGroupBusiness.ApplyNewSessionMembershipAsync(conn, tx, _sessions, _groups,
                session, _options.AgentsGroupMaxDepth, ct);
            await _sessions.InsertAsync(conn, tx, session, ct);
            await PersistAttachmentsAsync(conn, tx, session.InternalSessionId,
                session.IdempotencyKey, persistedInput, ct);
            // El prompt inicial forma parte del chat y comparte el mismo orden global que la salida.
            // Su SourceEventId es el turnRef del arranque: las esperas durables anclan en el.
            await _sessions.AppendOutputAsync(conn, tx, session.InternalSessionId,
                AgentTurnRefs.ForStart(session.IdempotencyKey), "user", session.Prompt,
                session.CreatedAt, ct, detail: SerializeHistoryInput(persistedInput));
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        // Antes del dispatch: la fila ya existe y las listas pueden pintarla arrancando aunque el
        // comando al runtime tarde o falle (el fallo llega luego como transicion a Failed).
        _changes?.Publish(session, previousStatus: null);

        // Una sesion de grupo arranca sabiendo quien es: id, grupo, padre y su credencial. Solo en
        // lo que recibe el runtime; el Prompt guardado y la burbuja del usuario no lo llevan.
        var runtimePrompt = session.Prompt;
        var runtimeInput = persistedInput;
        if (group is not null && SessionContextBlock(session, group) is { } context)
        {
            runtimePrompt = session.Prompt + "\n\n" + context;
            runtimeInput = [.. persistedInput, new AgentInputItemData { Type = "text", Text = context }];
        }

        await _sender.SendStartAsync(session.MachineId, new StartSessionCommand
        {
            CorrelationId = session.InternalSessionId,
            IdempotencyKey = session.IdempotencyKey,
            InternalSessionId = session.InternalSessionId,
            MachineId = session.MachineId,
            Provider = session.Provider,
            Repo = session.Repo,
            Worktree = session.Worktree,
            Prompt = runtimePrompt,
            Model = model,
            Title = session.Title,
            Thinking = session.Thinking
            ,Input = runtimeInput
        }, ct);

        return new StartSessionRs { Session = session };
    }

    private static bool HasCooperation(AgentSessionData session)
        => session.AgentsGroupID is not null || session.ParentInternalSessionId is not null ||
           session.AgentRole is not null || session.AgentCapabilities is not null;

    // Bloque de contexto con la credencial real. null si no hay credenciales configuradas (host sin
    // contenedor): la sesion arranca igual, solo que sin poder identificarse como remitente.
    private string? SessionContextBlock(AgentSessionData session, AgentsGroupData group)
        => _credentials is null
            ? null
            : AgentGroupRules.BuildSessionContext(session, group,
                _credentials.IssueSessionToken(session.OwnerUserId, session.InternalSessionId));

    // Cambia modelo y thinking de una sesion viva. El proveedor de la sesion es inmutable: el
    // LlmType debe ser del mismo ProviderKey. El runtime aplica el valor al respawn/resume o en
    // flags de turno (pi set_thinking_level; codex/claude leen session.LlmTypeID al reabrir).
    public async Task<UpdateSessionModelRs> UpdateSessionModelAsync(UpdateSessionModelRq rq, CancellationToken ct = default)
    {
        var internalId = (rq.InternalSessionId ?? "").Trim();
        if (internalId.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        if (rq.LlmTypeID <= 0) throw new InvalidOperationException("LlmTypeID es obligatorio.");

        await using var conn = await _factory.OpenAsync(ct);
        var session = EnsureOwned(await _sessions.GetByInternalIdAsync(conn, internalId, ct));

        var llm = await _lookups.GetLlmTypeByIdAsync(conn, rq.LlmTypeID, ct)
            ?? throw new InvalidOperationException($"El modelo {rq.LlmTypeID} no existe.");
        if (!string.Equals(session.Provider, llm.ProviderKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"El modelo {llm.Name} no pertenece al proveedor de la sesion ('{session.Provider}').");

        // Thinking omitido => se conserva el actual; si viene, se valida contra el MODELO nuevo.
        var thinking = rq.Thinking is null
            ? session.Thinking
            : (string.IsNullOrWhiteSpace(rq.Thinking) ? null : rq.Thinking.Trim().ToLowerInvariant());
        var allowedThinking = ResolveAllowedThinking(session.Provider, llm);
        if (thinking is not null && !allowedThinking.Contains(thinking, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Nivel de thinking no valido para {llm.Name}: '{thinking}'.");

        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _sessions.SetLlmAndThinkingAsync(conn, tx, internalId, llm.LlmTypeID, thinking, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        var updated = await _sessions.GetByInternalIdAsync(conn, internalId, ct)
            ?? throw new InvalidOperationException("La sesion no existe tras actualizar el modelo.");
        return new UpdateSessionModelRs { Session = updated };
    }

    public async Task SendMessageAsync(SendSessionMessageRq rq, CancellationToken ct = default)
    {
        var internalId = (rq.InternalSessionId ?? "").Trim();
        var message = (rq.Message ?? "").Trim();
        var input = AgentRichInput.Normalize(rq.Input, message).ToList();
        ValidateInput(input);
        if (message.Length == 0)
            message = string.Join("\n", input.Where(x => string.Equals(x.Type, "text", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Text).Where(x => !string.IsNullOrWhiteSpace(x))!);
        if (internalId.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        if (input.Count == 0) throw new InvalidOperationException("El mensaje no puede estar vacio.");

        await using var conn = await _factory.OpenAsync(ct);
        var session = EnsureOwned(await _sessions.GetByInternalIdAsync(conn, internalId, ct));
        var resuming = IsTerminal(session.Status);
        if (resuming && (!IsResumable(session) ||
            _providers.Find(session.Provider)?.Capabilities.SupportsResume != true))
            throw new InvalidOperationException(
                $"La sesion esta {session.Status} y no se puede reanudar sin un identificador nativo recuperable.");
        if (!_sender.IsMachineOnline(session.MachineId))
            throw new InvalidOperationException("La maquina de la sesion no esta conectada.");
        if (await _aux.GetActiveCompactionAsync(conn, internalId, ct) is not null)
            throw new InvalidOperationException("La sesion esta compactando el contexto.");

        var idempotencyKey = string.IsNullOrWhiteSpace(rq.IdempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : rq.IdempotencyKey.Trim();
        var requestedKind = string.IsNullOrWhiteSpace(rq.Kind) ? "auto" : rq.Kind.Trim().ToLowerInvariant();
        var active = session.Status is SessionStatus.Starting or SessionStatus.Running;
        var provider = _providers.Resolve(session.Provider);
        if (requestedKind is not ("auto" or "turn" or "steer" or "followup"))
            throw new InvalidOperationException("Kind no valido.");
        // All message clients must be able to reopen a terminal conversation, including
        // older clients that explicitly send followUp or steer based on stale UI state.
        // A terminal session has no active turn to steer and no future turn to flush a
        // follow-up queue, so both map to a new turn. Preserve the Owl/native IDs.
        var kind = resuming ? "turn" : requestedKind == "auto"
            ? active && provider.Capabilities.SupportsSteering ? "steer" : active ? "followUp" : "turn"
            : requestedKind;
        if (kind == "turn" && requestedKind != "auto" && session.Status != SessionStatus.Idle && !resuming)
            throw new InvalidOperationException("turn solo se admite en Idle o en una sesion terminal recuperable.");
        if (kind == "steer" && (!active || !provider.Capabilities.SupportsSteering)) throw new InvalidOperationException("steer no esta disponible.");
        if (kind == "followup" && !provider.Capabilities.SupportsFollowUp) throw new InvalidOperationException("followUp no esta disponible.");

        var persistedInput = input.ToList();
        var runtimeMessage = message;
        var runtimeInput = persistedInput;
        // Sesion de grupo (mig. 118): un mensaje del propietario no puede abrir un bloque de servidor
        // (sobre de agente o contexto) y, si se pide, lleva el contexto de la sesion. Las sesiones sin
        // grupo, es decir todas las legacy, reciben el mensaje exactamente igual que antes.
        if (session.AgentsGroupID is not null)
        {
            message = AgentGroupRules.NeutralizeMarkers(message);
            foreach (var item in persistedInput.Where(IsTextItem))
                item.Text = AgentGroupRules.NeutralizeMarkers(item.Text ?? "");
            runtimeMessage = message;
            if (rq.IncludeSessionContext &&
                await _groups.GetAsync(conn, null, CurrentOwner, session.AgentsGroupID.Value, ct) is { } group &&
                SessionContextBlock(session, group) is { } context)
            {
                runtimeMessage = message + "\n\n" + context;
                runtimeInput = [.. persistedInput, new AgentInputItemData { Type = "text", Text = context }];
            }
        }

        await DeliverAsync(conn, session, kind, resuming, idempotencyKey, message, persistedInput,
            runtimeMessage, runtimeInput, ct);
    }

    private static bool IsTextItem(AgentInputItemData item)
        => string.Equals(item.Type, "text", StringComparison.OrdinalIgnoreCase);

    // Nucleo comun de sessions/send y de los mensajes entre agentes: burbuja + cola/resume en una
    // transaccion y despues el comando al runtime. persisted* es lo que se guarda y se ve en la salida;
    // runtime* es lo que recibe el agente (puede llevar su credencial). Comparten los items de imagen,
    // asi los adjuntos persistidos y los entregados son los mismos. Devuelve false en un replay.
    private async Task<bool> DeliverAsync(DbConnection conn, AgentSessionData session, string kind, bool resuming,
        string idempotencyKey, string persistedMessage, List<AgentInputItemData> persistedInput,
        string runtimeMessage, List<AgentInputItemData> runtimeInput, CancellationToken ct)
    {
        var internalId = session.InternalSessionId;
        // La burbuja se deduplica en DB. El comando se redispatcha siempre con la MISMA key: si el
        // primer dispatch fallo tras el commit, el bridge puede completar el retry; si ya lo proceso,
        // su contrato de idempotencia evita ejecutarlo dos veces.
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        bool inserted;
        try
        {
            await PersistAttachmentsAsync(conn, tx, internalId, idempotencyKey, persistedInput, ct);
            inserted = await _sessions.AppendOutputAsync(conn, tx, internalId,
                AgentTurnRefs.ForSend(idempotencyKey), "user", persistedMessage, DateTime.UtcNow, ct,
                detail: SerializeHistoryInput(persistedInput));
            if (inserted)
                await PruneIfNeededAsync(conn, tx, internalId, ct);
            // La cola guarda lo que recibira el runtime cuando se vacie (servidor, no se publica).
            if (kind == "followup")
                inserted &= await _aux.EnqueueInputAsync(conn, tx, internalId, idempotencyKey, kind,
                    JsonSerializer.Serialize(runtimeInput), ct);
            if (resuming && inserted &&
                !await _sessions.TryBeginResumeAsync(conn, tx, internalId, CurrentOwner, ct))
                throw new InvalidOperationException("La sesion cambio de estado durante la reanudacion; reintenta desde el estado actualizado.");
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }

        if (resuming && inserted)
        {
            // TryBeginResumeAsync la dejo en Starting: la lista la pinta arrancando ya.
            var previousStatus = session.Status;
            session.Status = SessionStatus.Starting;
            session.StatusReason = null;
            session.EndedAt = null;
            _outputSignal.Pulse(session.InternalSessionId);
            _changes?.Publish(session, previousStatus);
        }

        // Turn/steer conservan el reintento de dispatch legacy con la misma key; el runtime lo
        // deduplica. Follow-up, en cambio, ya es una cola persistida y nunca se redispatcha aquí.
        if (kind == "followup")
        {
            // Un follow-up explicito tambien puede llegar cuando ya esta Idle. En ese caso no habra
            // una futura transicion que despierte la cola, asi que se consume ahora.
            if (session.Status == SessionStatus.Idle)
                await DispatchNextQueuedInputAsync(session, ct);
            return inserted;
        }
        await _sender.SendMessageAsync(session.MachineId, new SendMessageCommand
        {
            CorrelationId = Guid.NewGuid().ToString("N"),
            IdempotencyKey = idempotencyKey,
            InternalSessionId = internalId,
            Message = runtimeMessage,
            Kind = kind,
            Input = runtimeInput
        }, ct);
        return inserted;
    }

    // ============================ mensajes entre agentes (mig. 118) ============================

    /// <summary>
    /// Mensaje identificado de una sesion a otra del mismo grupo. La identidad del remitente sale de su
    /// credencial de sesion, nunca de confiar en SenderInternalSessionId. No reanuda ni arranca
    /// sesiones y corta bucles por saltos de respuesta y por ritmo. Ver SendAgentMessageRq.
    /// </summary>
    public async Task<SendAgentMessageRs> SendAgentMessageAsync(SendAgentMessageRq rq, CancellationToken ct = default)
    {
        var credentials = _credentials
            ?? throw new AgentException(AgentErrorCodes.SenderIdentityInvalid,
                "Este host no emite credenciales de sesion: los mensajes identificados no estan disponibles.");
        var senderId = Trimmed(rq.SenderInternalSessionId);
        if (senderId is null || string.IsNullOrWhiteSpace(rq.SenderToken))
            throw new AgentException(AgentErrorCodes.SenderIdentityInvalid,
                "SenderInternalSessionId y SenderToken son obligatorios en un mensaje entre agentes.");

        var body = (rq.Message ?? "").Trim();
        var input = AgentRichInput.Normalize(rq.Input, body).ToList();
        ValidateInput(input);
        if (body.Length == 0)
            body = string.Join("\n", input.Where(IsTextItem).Select(x => x.Text).Where(x => !string.IsNullOrWhiteSpace(x))!);
        if (input.Count == 0 || body.Length == 0) throw new InvalidOperationException("El mensaje no puede estar vacio.");

        await using var conn = await _factory.OpenAsync(ct);
        if (!await AgentGroupSchema.IsAvailableAsync(conn, null, ct)) throw AgentsGroupBusiness.Unavailable();

        // Inexistente, de otro propietario o token ajeno: la misma respuesta, sin confirmar nada.
        var sender = await _sessions.GetByInternalIdAsync(conn, senderId, ct);
        if (sender is null || !IsOwned(sender) ||
            !credentials.VerifySessionToken(CurrentOwner, sender.InternalSessionId, rq.SenderToken))
            throw new AgentException(AgentErrorCodes.SenderIdentityInvalid,
                "No se pudo verificar al remitente: senderSessionId solo vale con el senderToken de esa sesion.");

        var maxHops = Math.Max(1, _options.AgentMessageMaxHops);
        var hop = 0;
        string? inReplyTo = null;
        string recipientId;
        if (Trimmed(rq.ReplyHandle) is { } rawHandle)
        {
            var handle = credentials.ReadReplyHandle(rawHandle)
                ?? throw new AgentException(AgentErrorCodes.Validation, "replyHandle no valido o caducado.");
            // Solo el destinatario del mensaje original puede usar su asa para responder.
            if (!string.Equals(handle.Owner, CurrentOwner, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(handle.To, sender.InternalSessionId, StringComparison.Ordinal))
                throw new AgentException(AgentErrorCodes.AgentMessageForbidden,
                    "Ese replyHandle no es de esta sesion: solo lo usa quien recibio el mensaje original.");
            recipientId = handle.From;
            if (Trimmed(rq.InternalSessionId) is { } explicitId &&
                !string.Equals(explicitId, recipientId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "InternalSessionId no coincide con el remitente del mensaje al que se responde.");
            hop = handle.Hop + 1;
            inReplyTo = handle.MessageId;
        }
        else
        {
            recipientId = Trimmed(rq.InternalSessionId)
                ?? throw new InvalidOperationException("InternalSessionId o ReplyHandle es obligatorio.");
        }
        if (hop > maxHops)
            throw new AgentException(AgentErrorCodes.AgentMessageLimit,
                $"La cadena de respuestas alcanzo el maximo de {maxHops} saltos. Resume el resultado al " +
                "coordinador en tu turno en vez de seguir respondiendo.");
        if (string.Equals(recipientId, sender.InternalSessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("Una sesion no puede enviarse mensajes a si misma.");

        var recipient = EnsureOwned(await _sessions.GetByInternalIdAsync(conn, recipientId, ct));
        if (sender.AgentsGroupID is null || recipient.AgentsGroupID != sender.AgentsGroupID)
            throw new AgentException(AgentErrorCodes.AgentMessageForbidden,
                "Remitente y destinatario no pertenecen al mismo grupo de agentes.");
        var group = await _groups.GetAsync(conn, null, CurrentOwner, sender.AgentsGroupID.Value, ct)
            ?? throw new AgentException(AgentErrorCodes.GroupNotFound, "El grupo no existe.");
        if (!AgentGroupRules.CanMessage(group.MessagePolicy, sender, recipient))
            throw new AgentException(AgentErrorCodes.AgentMessageForbidden,
                $"La politica '{group.MessagePolicy}' del grupo no permite este mensaje.");

        // Nunca reanuda ni arranca: eso es decision del propietario (owl_agent_resume / start).
        if (!AgentGroupRules.IsReachable(recipient.Status))
            throw new AgentException(AgentErrorCodes.RecipientNotActive,
                $"El destinatario esta {recipient.Status}: un mensaje entre agentes no reanuda sesiones. " +
                "Informa al coordinador; el propietario puede reanudarla con owl_agent_resume.");
        if (!_sender.IsMachineOnline(recipient.MachineId))
            throw new AgentException(AgentErrorCodes.RecipientNotActive, "La maquina del destinatario no esta conectada.");
        if (await _aux.GetActiveCompactionAsync(conn, recipient.InternalSessionId, ct) is not null)
            throw new AgentException(AgentErrorCodes.RecipientNotActive, "El destinatario esta compactando el contexto.");

        var kind = ResolveAgentDelivery(rq.Kind, recipient.Status, _providers.Resolve(recipient.Provider).Capabilities);

        if (!_messageLimiter.TryAcquire(CurrentOwner + "|" + sender.InternalSessionId, _options.AgentMessageMaxPerMinute))
            throw new AgentException(AgentErrorCodes.AgentMessageLimit,
                $"Demasiados mensajes de esta sesion (maximo {_options.AgentMessageMaxPerMinute} por minuto).");

        // La key del remitente se aisla por remitente: dos agentes con la misma key no se pisan en el
        // dedup del destinatario. El messageId sale de ella, asi un reintento repite el mismo mensaje.
        var idempotencyKey = Trimmed(rq.IdempotencyKey) is { } key
            ? "am-" + HashToken(CurrentOwner + "|" + sender.InternalSessionId + "|" + key)[..40]
            : "am-" + Guid.NewGuid().ToString("N");
        var messageId = idempotencyKey[3..27];
        var deliveryLabel = kind == "followup" ? "followUp" : kind;
        var replyHandle = credentials.IssueReplyHandle(new AgentReplyHandle(CurrentOwner, group.AgentsGroupID,
            sender.InternalSessionId, recipient.InternalSessionId, hop, messageId));
        var recipientToken = credentials.IssueSessionToken(CurrentOwner, recipient.InternalSessionId);

        var persistedText = AgentGroupRules.BuildEnvelope(sender, recipient, group, messageId, hop, maxHops,
            deliveryLabel, replyHandle, recipientToken: null, body);
        var runtimeText = AgentGroupRules.BuildEnvelope(sender, recipient, group, messageId, hop, maxHops,
            deliveryLabel, replyHandle, recipientToken, body);
        // Un unico bloque de texto (sobre + cuerpo) seguido de las imagenes del mensaje.
        var images = input.Where(item => !IsTextItem(item)).ToList();
        List<AgentInputItemData> persistedInput = [new() { Type = "text", Text = persistedText }, .. images];
        List<AgentInputItemData> runtimeInput = [new() { Type = "text", Text = runtimeText }, .. images];

        var created = await DeliverAsync(conn, recipient, kind, resuming: false, idempotencyKey, persistedText,
            persistedInput, runtimeText, runtimeInput, ct);
        _logger.LogInformation(
            "Mensaje entre agentes {MessageId}: {Sender} -> {Recipient} (grupo {Group}, salto {Hop}, {Delivery}, nuevo={Created}).",
            messageId, sender.InternalSessionId, recipient.InternalSessionId, group.AgentsGroupID, hop, deliveryLabel, created);

        var after = await _sessions.GetByInternalIdAsync(conn, recipient.InternalSessionId, ct) ?? recipient;
        return new SendAgentMessageRs
        {
            MessageId = messageId,
            RecipientInternalSessionId = recipient.InternalSessionId,
            SenderInternalSessionId = sender.InternalSessionId,
            AgentsGroupID = group.AgentsGroupID,
            Delivery = deliveryLabel,
            Hop = hop,
            MaxHops = maxHops,
            InReplyToMessageId = inReplyTo,
            TurnRef = AgentTurnRefs.ForSend(idempotencyKey),
            RecipientLastSeq = after.LastSeq,
            RecipientBeforeSeq = recipient.LastSeq,
            RecipientStatus = after.Status,
            Created = created
        };
    }

    // Entrega de un mensaje entre agentes sin reanudar nada: Idle = turno; activo = followUp en cola
    // (no interrumpe el trabajo del destinatario), o steer si se pide y el proveedor lo admite.
    internal static string ResolveAgentDelivery(string? requested, SessionStatus status,
        AgentProviderCapabilities capabilities)
    {
        var kind = string.IsNullOrWhiteSpace(requested) ? "auto" : requested.Trim().ToLowerInvariant();
        if (kind is not ("auto" or "turn" or "steer" or "followup"))
            throw new InvalidOperationException("Kind no valido.");
        if (!AgentGroupRules.IsReachable(status))
            throw new AgentException(AgentErrorCodes.RecipientNotActive, $"El destinatario esta {status}.");
        if (status == SessionStatus.Idle) return "turn";

        var active = status is SessionStatus.Starting or SessionStatus.Running;
        switch (kind)
        {
            case "turn":
                throw new InvalidOperationException("turn solo se admite con el destinatario Idle; usa auto o followUp.");
            case "steer":
                return active && capabilities.SupportsSteering
                    ? "steer"
                    : throw new InvalidOperationException("steer no esta disponible para el destinatario ahora.");
            default:
                if (capabilities.SupportsFollowUp) return "followup";
                if (kind == "auto" && active && capabilities.SupportsSteering) return "steer";
                throw new AgentException(AgentErrorCodes.RecipientNotActive,
                    "El destinatario esta ocupado y su proveedor no admite cola de followUp.");
        }
    }

    public async Task StopSessionAsync(StopSessionRq rq, CancellationToken ct = default)
    {
        var internalId = (rq.InternalSessionId ?? "").Trim();
        if (internalId.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");

        await using var conn = await _factory.OpenAsync(ct);
        var session = EnsureOwned(await _sessions.GetByInternalIdAsync(conn, internalId, ct));
        if (!_sender.IsMachineOnline(session.MachineId))
            throw new InvalidOperationException("La maquina de la sesion no esta conectada.");

        // Optimista: el estado pasa a Stopped cuando el bridge confirme via SessionStatusChanged.
        await _sender.SendStopAsync(session.MachineId, new StopSessionCommand
        {
            CorrelationId = Guid.NewGuid().ToString("N"),
            IdempotencyKey = string.IsNullOrWhiteSpace(rq.IdempotencyKey) ? Guid.NewGuid().ToString("N") : rq.IdempotencyKey.Trim(),
            InternalSessionId = internalId
        }, ct);
    }

    public async Task<GetSessionUsageRs> GetSessionUsageAsync(string internalSessionId, long afterId, int limit,
        CancellationToken ct = default)
    {
        var id = (internalSessionId ?? "").Trim();
        if (id.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        await using var conn = await _factory.OpenAsync(ct);
        EnsureOwned(await _sessions.GetByInternalIdAsync(conn, id, ct));
        var history = await _aux.ListUsageAsync(conn, id, Math.Max(0, afterId), Math.Clamp(limit, 1, 500), ct);
        return new GetSessionUsageRs { Summary = await _aux.GetUsageSummaryAsync(conn, id, ct), History = history,
            LastUsageId = history.Count == 0 ? Math.Max(0, afterId) : history[^1].UsageId };
    }

    public async Task<(AgentSessionAttachmentData Data, byte[] Content)> GetAttachmentAsync(string internalSessionId,
        string attachmentId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        EnsureOwned(await _sessions.GetByInternalIdAsync(conn, internalSessionId, ct));
        return await _aux.GetAttachmentAsync(conn, internalSessionId, attachmentId, ct)
            ?? throw new AgentException(AgentErrorCodes.SessionNotFound, "El adjunto no existe.");
    }

    public async Task<CompactSessionRs> CompactSessionAsync(CompactSessionRq rq, CancellationToken ct = default)
    {
        var id = (rq.InternalSessionId ?? "").Trim();
        if (id.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        var key = ResolveIdempotencyKey(rq.IdempotencyKey);
        await using var conn = await _factory.OpenAsync(ct);
        var session = EnsureOwned(await _sessions.GetByInternalIdAsync(conn, id, ct));
        if (session.Status != SessionStatus.Idle) throw new InvalidOperationException("La sesion debe estar Idle para compactar.");
        var provider = _providers.Resolve(session.Provider);
        if (!provider.Capabilities.SupportsManualCompaction)
            throw new InvalidOperationException($"El proveedor '{provider.Key}' no admite compactacion manual.");
        var existing = await _aux.GetCompactionByKeyAsync(conn, id, key, ct);
        if (existing is not null) return new CompactSessionRs { OperationId = existing.OperationId, Status = existing.Status };
        if (await _aux.GetActiveCompactionAsync(conn, id, ct) is not null)
            throw new InvalidOperationException("Ya hay una compactacion en curso.");
        var operation = new SessionCompactionData { OperationId = Guid.NewGuid().ToString("N"), InternalSessionId = id,
            Status = "started", CreatedAt = DateTime.UtcNow };
        await using (var tx = (DbTransaction)await conn.BeginTransactionAsync(ct))
        {
            await _aux.InsertCompactionAsync(conn, tx, operation, key, ct);
            await AppendLedgerAsync(conn, tx, session, "compaction", $"compaction:{operation.OperationId}:started",
                operation, operation.CreatedAt, ct);
            await tx.CommitAsync(ct);
        }
        await NotifyCompactionObserversAsync(session, operation, ct);
        await _sender.SendCompactAsync(session.MachineId, new CompactSessionCommand { CorrelationId = Guid.NewGuid().ToString("N"),
            IdempotencyKey = key, InternalSessionId = id, OperationId = operation.OperationId }, ct);
        return new CompactSessionRs { OperationId = operation.OperationId, Status = operation.Status };
    }

    // Snapshot ya extraido del resultado completo. No crea la tabla: si la mig. 119 no esta, no hace nada.
    public async Task PublishSessionTodoAsync(string internalSessionId, string? messageId,
        AgentTodoSnapshot snapshot, CancellationToken ct = default)
    {
        if (!_options.Todos.Enabled || snapshot is null) return;
        var sessionId = (internalSessionId ?? "").Trim();
        var toolId = (messageId ?? "").Trim();
        if (sessionId.Length == 0 || toolId.Length == 0) return;

        await using var conn = await _factory.OpenAsync(ct);
        if (!await AgentTodoSchema.IsAvailableAsync(conn, null, ct)) return;
        var final = await _todos.FindFinalSeqAsync(conn, sessionId, toolId, ct);
        if (final is null) return;

        var applied = await _todos.UpsertAsync(conn, new AgentSessionTodoWrite
        {
            InternalSessionId = sessionId,
            Provider = "pi",
            Source = "live",
            Version = final.Value.Seq,
            SourceEventId = final.Value.SourceEventId,
            Items = snapshot.Items,
            IsPartial = snapshot.IsPartial,
            UpdatedAt = snapshot.UpdatedAt == default ? DateTime.UtcNow : snapshot.UpdatedAt
        }, ct);
        if (!applied || _changes is null) return;
        var session = await _sessions.GetByInternalIdAsync(conn, sessionId, ct);
        if (session is not null) _changes.Publish(session, session.Status);
    }

    public async Task<GetSessionTodosRs> GetSessionTodosAsync(GetSessionTodosRq rq, CancellationToken ct = default)
    {
        var session = await RequireOwnedSession(rq.InternalSessionId, ct);
        var rs = new GetSessionTodosRs
        {
            InternalSessionId = session.InternalSessionId,
            Provider = session.Provider
        };
        if (!_options.Todos.Enabled) return rs;

        await using var conn = await _factory.OpenAsync(ct);
        if (!await AgentTodoSchema.IsAvailableAsync(conn, null, ct)) return rs;
        var row = await _todos.GetAsync(conn, session.InternalSessionId, ct);
        var snapshot = row?.ToSnapshot();
        if (snapshot is null)
        {
            row = await BackfillTranscriptAsync(session, conn, ct) ?? row;
            snapshot = row?.ToSnapshot();
        }
        if (row is null || snapshot is null) return rs;
        if (rq.KnownVersion is long known && known == row.Version)
        {
            rs.NotModified = true;
            return rs;
        }

        snapshot.Summary = AgentTodoSummaryBuilder.Compact(snapshot.Summary ?? new AgentTodoSummary());
        rs.Snapshot = snapshot;
        return rs;
    }

    // Una sesion, un fichero. No recorre el resto de sesiones ni toca una sesion con turno activo.
    private async Task<AgentSessionTodoRow?> BackfillTranscriptAsync(AgentSessionData session, DbConnection conn,
        CancellationToken ct)
    {
        if (!_options.Todos.BackfillOnRead) return null;
        if (!string.Equals(session.Provider?.Trim(), "pi", StringComparison.OrdinalIgnoreCase)) return null;
        if (session.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running) return null;

        string? file;
        try
        {
            file = PiTodoJsonlLocator.Find(AgentRuntimePaths.PiSessionRoot(_options.PiSessionRootDir, _options.DataDirectory), session.InternalSessionId, session.ExternalSessionId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "No se pudo localizar el JSONL de tareas sesion={Session}", session.InternalSessionId);
            return null;
        }
        if (file is null) return null;

        PiTodoTranscriptReplay.ReplayHit? replay;
        DateTime updated;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length is 0 or > PiTodoJsonlLocator.MaxBytes) return null;
            updated = info.LastWriteTimeUtc;
            replay = PiTodoTranscriptReplay.Replay(PiTodoJsonlLocator.ReadLines(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "No se pudo leer el JSONL de tareas sesion={Session}", session.InternalSessionId);
            return null;
        }
        if (replay is null) return null;

        var applied = await _todos.UpsertAsync(conn, new AgentSessionTodoWrite
        {
            InternalSessionId = session.InternalSessionId,
            Provider = "pi",
            Source = "transcript",
            Version = replay.Snapshot.Version,
            Items = replay.Snapshot.Items,
            IsPartial = false,
            UpdatedAt = updated
        }, ct);
        if (!applied) return await _todos.GetAsync(conn, session.InternalSessionId, ct);
        if (_changes is not null)
        {
            var fresh = await _sessions.GetByInternalIdAsync(conn, session.InternalSessionId, ct);
            if (fresh is not null) _changes.Publish(fresh, fresh.Status);
        }
        return await _todos.GetAsync(conn, session.InternalSessionId, ct);
    }

    public async Task<GetMachinesRs> GetMachinesAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        var machines = await _machines.ListAsync(conn, CurrentOwner, ct);
        return new GetMachinesRs { Machines = ApplyLocalPresence(machines, _runtime) };
    }

    /// <summary>
    /// La presencia de la maquina local se lee del runtime de ESTE proceso, no de la fila: tras un
    /// reinicio o una parada brusca la fila puede seguir en IsOnline=1 aunque el runtime aun no haya
    /// dado su primer latido, y entonces la lista diria "online" mientras el arranque responde
    /// "La maquina no esta conectada". Las maquinas remotas conservan la presencia de la fila.
    /// </summary>
    internal static List<MachineData> ApplyLocalPresence(List<MachineData> machines, ILocalAgentRuntime runtime)
    {
        if (!runtime.Enabled || string.IsNullOrWhiteSpace(runtime.MachineId)) return machines;
        foreach (var machine in machines.Where(machine =>
                     string.Equals(machine.MachineId, runtime.MachineId, StringComparison.OrdinalIgnoreCase)))
        {
            machine.IsOnline = runtime.IsOnline;
            machine.RuntimeAvailable = machine.RuntimeAvailable && runtime.IsOnline;
        }
        return machines;
    }

    public async Task<RegisterMachineRs> RegisterMachineAsync(RegisterMachineRq rq, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.AdminToken))
            throw new InvalidOperationException("El registro de maquinas esta deshabilitado (falta Agents:AdminToken).");
        if (string.IsNullOrWhiteSpace(rq.AdminToken) || !FixedTimeEquals(rq.AdminToken, _options.AdminToken))
            throw new UnauthorizedAccessException("AdminToken invalido.");

        var machineId = (rq.MachineId ?? "").Trim();
        if (machineId.Length == 0) throw new InvalidOperationException("MachineId es obligatorio.");
        var displayName = string.IsNullOrWhiteSpace(rq.DisplayName) ? machineId : rq.DisplayName.Trim();

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _machines.UpsertAsync(conn, tx, machineId, CurrentOwner, displayName, HashToken(token), ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        return new RegisterMachineRs { MachineId = machineId, MachineToken = token };
    }

    /// <summary>
    /// Alta/actualizacion de un consumidor de la API (owl.AgentApiClient, mig. 027). Devuelve el token
    /// en claro UNA sola vez; en DB solo queda su SHA-256. Requiere Agents:AdminToken, igual que el
    /// aprovisionamiento de maquinas.
    /// </summary>
    public async Task<RegisterAgentApiClientRs> RegisterApiClientAsync(RegisterAgentApiClientRq rq,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.AdminToken))
            throw new InvalidOperationException("El alta de clientes API esta deshabilitada (falta Agents:AdminToken).");
        if (string.IsNullOrWhiteSpace(rq.AdminToken) || !FixedTimeEquals(rq.AdminToken, _options.AdminToken))
            throw new UnauthorizedAccessException("AdminToken invalido.");

        var clientId = (rq.ClientId ?? "").Trim();
        if (clientId.Length == 0) throw new InvalidOperationException("ClientId es obligatorio.");
        var name = string.IsNullOrWhiteSpace(rq.Name) ? clientId : rq.Name.Trim();
        var owner = string.IsNullOrWhiteSpace(rq.OwnerUserId) ? clientId : rq.OwnerUserId.Trim();
        var scopes = string.IsNullOrWhiteSpace(rq.Scopes) ? null : rq.Scopes.Trim();

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _apiClients.UpsertAsync(conn, tx, clientId, name, owner, HashToken(token), scopes,
                Math.Max(0, rq.RateLimitPerMinute), ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        return new RegisterAgentApiClientRs { ClientId = clientId, OwnerUserId = owner, ApiKey = token };
    }

    // ============================ cara bridge (hub) ============================

    public async Task<bool> ValidateMachineTokenAsync(string machineId, string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(token)) return false;
        await using var conn = await _factory.OpenAsync(ct);
        var hash = await _machines.GetTokenHashAsync(conn, machineId, ct);
        return hash is not null && FixedTimeEqualsHex(hash, HashToken(token));
    }

    public async Task SetMachinePresenceAsync(string machineId, bool online, bool runtimeAvailable, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        await _machines.SetPresenceAsync(conn, machineId, online, runtimeAvailable, DateTime.UtcNow, ct);
        // Las sesiones de la maquina pueden ser de cualquier propietario: aviso general de releer.
        if (!online && await _sessions.MarkActiveUnknownForMachineAsync(conn, machineId, ct) > 0)
            _changes?.PublishResync();
    }

    public async Task OnSessionStartedAsync(SessionStartedEvent evt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(evt.InternalSessionId) || string.IsNullOrWhiteSpace(evt.ExternalSessionId)) return;
        var startedAt = evt.StartedAt == default ? DateTime.UtcNow : evt.StartedAt;
        await using var conn = await _factory.OpenAsync(ct);
        // Lectura previa (sin tx, como en OnSessionStatusChangedAsync) solo para avisar a las listas
        // del paso Queued/Starting -> Running que hace SetStartedAsync.
        var session = _changes is null ? null
            : await _sessions.GetByInternalIdAsync(conn, evt.InternalSessionId, ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _sessions.SetStartedAsync(conn, tx, evt.InternalSessionId, evt.ExternalSessionId,
                startedAt, ct);
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }

        if (session is { Status: SessionStatus.Queued or SessionStatus.Starting })
        {
            var previousStatus = session.Status;
            session.Status = SessionStatus.Running;
            session.ExternalSessionId = evt.ExternalSessionId;
            session.StartedAt ??= startedAt;
            _outputSignal.Pulse(session.InternalSessionId);
            _changes?.Publish(session, previousStatus);
        }
    }

    public async Task OnSessionStatusChangedAsync(SessionStatusChangedEvent evt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(evt.InternalSessionId)) return;
        var status = MapStatus(evt.Status);
        var endedAt = IsTerminal(status) ? DateTime.UtcNow : (DateTime?)null;

        await using var conn = await _factory.OpenAsync(ct);
        // Se lee antes de la transaccion (comando sin tx en la conexion) para conocer el estado previo
        // y decidir si es una transicion real; la sesion completa viaja luego a los observers.
        var session = await _sessions.GetByInternalIdAsync(conn, evt.InternalSessionId, ct);
        if (session is null) return;
        var previousStatus = session.Status;

        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _sessions.SetStatusAsync(conn, tx, evt.InternalSessionId, status, evt.Reason, endedAt, ct);
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }

        // Solo en transicion real: reconcile y reenvios repetirian el trabajo de los observers (captura
        // de plan, push...). Un observer que falle se loguea y no rompe ni la transicion ni al resto.
        if (previousStatus != status)
        {
            session.Status = status;
            session.StatusReason = evt.Reason;
            session.EndedAt = endedAt;
            _outputSignal.Pulse(session.InternalSessionId);
            _changes?.Publish(session, previousStatus);
            await NotifyObserversAsync(session, previousStatus, evt.Reason, ct);
            if (status == SessionStatus.Idle)
                await DispatchNextQueuedInputAsync(session, ct);
        }
    }

    private async Task DispatchNextQueuedInputAsync(AgentSessionData session, CancellationToken ct)
    {
        if (!_sender.IsMachineOnline(session.MachineId)) return;

        QueuedAgentInputData? queued;
        await using (var conn = await _factory.OpenAsync(ct))
        await using (var tx = (DbTransaction)await conn.BeginTransactionAsync(ct))
        {
            try
            {
                queued = await _aux.ClaimNextInputAsync(conn, tx, session.InternalSessionId, ct);
                await tx.CommitAsync(ct);
            }
            catch { await tx.RollbackAsync(ct); throw; }
        }
        if (queued is null) return;

        try
        {
            var input = JsonSerializer.Deserialize<List<AgentInputItemData>>(queued.InputJson) ?? [];
            var message = string.Join("\n", input
                .Where(item => string.Equals(item.Type, "text", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Text).Where(value => !string.IsNullOrWhiteSpace(value))!);
            await _sender.SendMessageAsync(session.MachineId, new SendMessageCommand
            {
                CorrelationId = Guid.NewGuid().ToString("N"),
                IdempotencyKey = queued.IdempotencyKey,
                InternalSessionId = session.InternalSessionId,
                Message = message,
                Kind = "turn",
                Input = input
            }, ct);
            await SetQueuedInputStatusAsync(queued.QueueId, "dispatched", DateTime.UtcNow, ct);
        }
        catch
        {
            // El siguiente Idle o reintento explicito volvera a reclamarlo; nunca se pierde la FIFO.
            await SetQueuedInputStatusAsync(queued.QueueId, "pending", null, CancellationToken.None);
            throw;
        }
    }

    private async Task SetQueuedInputStatusAsync(long queueId, string status, DateTime? dispatchedAt,
        CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _aux.SetInputQueueStatusAsync(conn, tx, queueId, status, dispatchedAt, ct);
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    private async Task NotifyObserversAsync(AgentSessionData session, SessionStatus previous,
        string? reason, CancellationToken ct)
    {
        foreach (var observer in _observers)
        {
            try
            {
                await observer.OnStatusChangedAsync(session, previous, reason, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Observer {Observer} fallo en la sesion {Session}.",
                    observer.GetType().Name, session.InternalSessionId);
            }
        }
    }

    private async Task NotifyUsageObserversAsync(AgentSessionData session, SessionUsageData usage,
        CancellationToken ct)
    {
        foreach (var observer in _observers)
        {
            try { await observer.OnUsageChangedAsync(session, usage, ct); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Observer {Observer} fallo al publicar uso de sesion {Session}.",
                    observer.GetType().Name, session.InternalSessionId);
            }
        }
    }

    private async Task NotifyCompactionObserversAsync(AgentSessionData session,
        SessionCompactionData compaction, CancellationToken ct)
    {
        foreach (var observer in _observers)
        {
            try { await observer.OnCompactionAsync(session, compaction, ct); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Observer {Observer} fallo al publicar compactacion de sesion {Session}.",
                    observer.GetType().Name, session.InternalSessionId);
            }
        }
    }

    public async Task OnReconcileAsync(ReconcileSessionsEvent evt, CancellationToken ct = default)
    {
        await SetMachinePresenceAsync(evt.MachineId, online: true, runtimeAvailable: evt.RuntimeAvailable, ct);

        await using var conn = await _factory.OpenAsync(ct);

        // Resolucion ANTES de abrir la transaccion: un comando sin tx sobre una conexion con tx
        // pendiente lanza InvalidOperationException (SqlClient exige asignar la Transaction).
        var resolved = new List<(string InternalId, string Status)>();
        foreach (var item in evt.Sessions)
        {
            var internalId = item.InternalSessionId;
            if (string.IsNullOrWhiteSpace(internalId) && !string.IsNullOrWhiteSpace(item.ExternalSessionId))
                internalId = await _sessions.ResolveInternalIdByExternalSessionAsync(conn, evt.MachineId, item.ExternalSessionId, ct);

            if (string.IsNullOrWhiteSpace(internalId)) continue; // huerfana: ignorada en Fase 1
            resolved.Add((internalId!, item.Status));
        }
        if (resolved.Count == 0) return;

        // El worker reconcilia en cada ciclo las sesiones vivas: solo las que de verdad cambian de
        // estado llegan a las listas, para no repintarlas cada pocos segundos.
        var changed = new List<(string InternalId, SessionStatus Previous)>();
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            foreach (var (internalId, rawStatus) in resolved)
            {
                var status = MapStatus(rawStatus);
                var endedAt = IsTerminal(status) ? DateTime.UtcNow : (DateTime?)null;
                var previous = await _sessions.SetStatusAsync(conn, tx, internalId, status, "reconcile", endedAt, ct);
                if (previous is { } before && before != status) changed.Add((internalId, before));
            }
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }

        await PublishPersistedChangesAsync(conn, changed, ct);
    }

    // Relee tras el commit las sesiones que cambiaron por una escritura que no traia la fila (reconcile,
    // error del bridge) y las publica. Sin suscriptores ni cambios no cuesta ninguna consulta.
    private async Task PublishPersistedChangesAsync(DbConnection conn,
        IReadOnlyList<(string InternalId, SessionStatus Previous)> changed, CancellationToken ct)
    {
        if (_changes is null || changed.Count == 0) return;
        foreach (var (internalId, previous) in changed)
        {
            try
            {
                if (await _sessions.GetByInternalIdAsync(conn, internalId, ct) is { } session)
                    _changes.Publish(session, previous);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // La transicion ya esta persistida: un aviso perdido solo retrasa el repintado.
                _logger.LogWarning(ex, "No se pudo publicar el cambio de la sesion {Session}.", internalId);
            }
        }
    }

    public Task OnHeartbeatAsync(HeartbeatEvent evt, CancellationToken ct = default)
        => SetMachinePresenceAsync(evt.MachineId, online: true, runtimeAvailable: evt.RuntimeAvailable, ct);

    public async Task OnBridgeErrorAsync(BridgeErrorEvent evt, CancellationToken ct = default)
    {
        _logger.LogWarning("BridgeError {Code} sesion={Session}: {Message}", evt.Code, evt.InternalSessionId, evt.Message);
        if (!evt.Retryable && !string.IsNullOrWhiteSpace(evt.InternalSessionId))
        {
            await using var conn = await _factory.OpenAsync(ct);
            SessionStatus? previous;
            await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                previous = await _sessions.SetStatusAsync(conn, tx, evt.InternalSessionId!, SessionStatus.Failed, evt.Code, DateTime.UtcNow, ct);
                await tx.CommitAsync(ct);
            }
            catch { await tx.RollbackAsync(ct); throw; }

            if (previous is { } before && before != SessionStatus.Failed)
                await PublishPersistedChangesAsync(conn, [(evt.InternalSessionId!, before)], ct);
        }
    }

    /// <summary>Impide que un bridge autenticado publique eventos de sesiones asignadas a otra maquina.</summary>
    public async Task EnsureSessionMachineAsync(string? internalSessionId, string machineId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(internalSessionId)) return;
        await using var conn = await _factory.OpenAsync(ct);
        var session = await _sessions.GetByInternalIdAsync(conn, internalSessionId.Trim(), ct)
            ?? throw new AgentException(AgentErrorCodes.SessionNotFound, "La sesion no existe.");
        if (!string.Equals(session.MachineId, machineId, StringComparison.Ordinal))
            throw new AgentException(AgentErrorCodes.Validation,
                "La sesion no pertenece a la maquina autenticada.");
    }

    // ============================ helpers ============================

    private async Task PersistAttachmentsAsync(DbConnection conn, DbTransaction tx, string sessionId,
        string idempotencyKey, IList<AgentInputItemData> input, CancellationToken ct)
    {
        for (var index = 0; index < input.Count; index++)
        {
            var item = input[index];
            if (!string.Equals(item.Type, "image", StringComparison.OrdinalIgnoreCase)) continue;
            var content = Convert.FromBase64String(item.DataBase64 ?? "");
            item.AttachmentId ??= "att_" + HashToken($"{sessionId}:{idempotencyKey}:{index}")[..40];
            item.Name = string.IsNullOrWhiteSpace(item.Name)
                ? $"image-{index + 1}"
                : Path.GetFileName(item.Name.Trim());
            item.MimeType = item.MimeType?.Trim().ToLowerInvariant();
            await _aux.InsertAttachmentAsync(conn, tx, new AgentSessionAttachmentData
            {
                AttachmentId = item.AttachmentId,
                InternalSessionId = sessionId,
                Name = item.Name,
                MimeType = item.MimeType!,
                Length = content.LongLength,
                CreatedAt = DateTime.UtcNow
            }, content, ct);
        }
    }

    private static string SerializeHistoryInput(IEnumerable<AgentInputItemData> input)
        => JsonSerializer.Serialize(input.Select(item => new AgentInputItemData
        {
            Type = item.Type,
            Text = item.Text,
            Name = item.Name,
            MimeType = item.MimeType,
            AttachmentId = item.AttachmentId,
            DataBase64 = null
        }));

    private static bool IsTerminal(SessionStatus s)
        => s is SessionStatus.Completed or SessionStatus.Stopped or SessionStatus.Failed;

    // Completed/Stopped/Failed terminan una ejecucion, no la conversacion persistida. Los cuatro
    // runtimes pueden reabrirla cuando ya existe su id externo (Claude resume, Codex thread, Pi dir,
    // Grok id). Failed debe ser recuperable para poder cambiar un modelo retirado y reintentar.
    private static bool IsResumable(BaseTypes.Entities.Agents.AgentSessionData session)
        => (session.Status is SessionStatus.Completed or SessionStatus.Stopped or SessionStatus.Failed) &&
           !string.IsNullOrWhiteSpace(session.ExternalSessionId);

    private static void ValidateInput(IReadOnlyList<AgentInputItemData> input)
    {
        if (input.Count == 0) return;
        var images = input.Where(x => string.Equals(x.Type, "image", StringComparison.OrdinalIgnoreCase)).ToList();
        if (images.Count > 4) throw new InvalidOperationException("Se admiten como máximo 4 imágenes.");
        if (input.Any(x => !string.Equals(x.Type, "text", StringComparison.OrdinalIgnoreCase) &&
                           !string.Equals(x.Type, "image", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Input solo admite bloques text o image.");

        long total = 0;
        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image.DataBase64) || string.IsNullOrWhiteSpace(image.MimeType))
                throw new InvalidOperationException("La imagen requiere mimeType y dataBase64.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(image.DataBase64); }
            catch (FormatException) { throw new InvalidOperationException("dataBase64 de imagen no es válido."); }
            total += bytes.LongLength;
            if (total > 10L * 1024 * 1024) throw new InvalidOperationException("Las imágenes no pueden superar 10 MiB en total.");
            var mime = image.MimeType.Trim().ToLowerInvariant();
            var actual = bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
                : bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF ? "image/jpeg"
                : bytes.Length >= 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP" ? "image/webp"
                : null;
            if (actual is null || !string.Equals(actual, mime, StringComparison.Ordinal))
                throw new InvalidOperationException("La imagen debe ser PNG, JPEG o WebP y coincidir con su MIME.");
        }
    }

    // Acepta nombres del enum backend y estados crudos de los providers (running/idle/completed...).
    private static SessionStatus MapStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SessionStatus.Unknown;
        if (Enum.TryParse<SessionStatus>(raw, ignoreCase: true, out var parsed)) return parsed;

        return raw.Trim().ToLowerInvariant() switch
        {
            "running" or "active" or "busy" or "working" or "in_progress" => SessionStatus.Running,
            "starting" or "spawning" or "launching" => SessionStatus.Starting,
            "queued" or "pending" => SessionStatus.Queued,
            "idle" or "waiting" or "waiting_permission" or "waitingpermission" or "permission" or "needs_input" => SessionStatus.Idle,
            "completed" or "complete" or "done" or "finished" or "success" => SessionStatus.Completed,
            "stopped" or "cancelled" or "canceled" or "killed" or "aborted" => SessionStatus.Stopped,
            "failed" or "error" or "errored" or "crashed" => SessionStatus.Failed,
            _ => SessionStatus.Unknown
        };
    }

    private static string HashToken(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string ResolveOutputEventId(SessionOutputEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.SourceEventId)) return $"bridge:{evt.Seq}";
        var value = evt.SourceEventId.Trim();
        return value.Length <= 200 ? value : "event:" + HashToken(value);
    }

    // El MessageId lo fabrica el proveedor (tool_use_id, itemId, toolCallId ACP...) y puede exceder
    // el ancho de la columna: truncar en SQL abortaria el INSERT y dejaria la sesion muda, asi que
    // se degrada a hash estable igual que el SourceEventId. Cubre tambien al bridge remoto.
    private static string? ResolveOutputMessageId(SessionOutputEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.MessageId)) return null;
        var value = evt.MessageId.Trim();
        return value.Length <= 200 ? value : "msg:" + HashToken(value);
    }

    private static bool FixedTimeEqualsHex(string a, string b)
        => FixedTimeEquals(a, b);

    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(a ?? ""), Encoding.UTF8.GetBytes(b ?? ""));
}
