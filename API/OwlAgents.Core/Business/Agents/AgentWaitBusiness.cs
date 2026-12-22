using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Business.Agents;

// Cara cliente de las esperas durables (owl.AgentWait, mig. 117): registrar, leer resultado y dejar
// de observar. Todas las lecturas y escrituras filtran por el propietario de la llamada; una espera
// ajena se responde como inexistente, igual que una sesion ajena. Nada de aqui arranca, manda ni para
// sesiones: parar un agente sigue siendo exclusivo de /sessions/stop.
public sealed class AgentWaitBusiness
{
    private const int MaxEventsPerRead = 500;

    private readonly IAgentDbConnectionFactory _factory;
    private readonly AgentWaitDatabase _waits;
    private readonly AgentSessionDatabase _sessions;
    private readonly AgentWaitCoordinator _coordinator;
    private readonly IAgentCallerContext _caller;
    private readonly AgentRuntimeOptions _options;
    private readonly ILogger<AgentWaitBusiness> _logger;

    public AgentWaitBusiness(IAgentDbConnectionFactory factory, AgentWaitDatabase waits, AgentSessionDatabase sessions,
        AgentWaitCoordinator coordinator, IAgentCallerContext caller, IOptions<AgentRuntimeOptions> options,
        ILogger<AgentWaitBusiness> logger)
    {
        _factory = factory;
        _waits = waits;
        _sessions = sessions;
        _coordinator = coordinator;
        _caller = caller;
        _options = options.Value;
        _logger = logger;
    }

    private string CurrentOwner => _caller.OwnerUserId;

    /// <summary>
    /// Crea o recupera una espera. Reintentar con la misma idempotencyKey (o, sin ella, con los mismos
    /// miembros y anclas) devuelve la misma espera; la misma key con otro contenido es un conflicto.
    /// </summary>
    public async Task<RegisterAgentWaitRs> RegisterAsync(RegisterAgentWaitRq rq, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rq);
        var requested = NormalizeMembers(rq.Members);
        var poolId = Bounded(rq.PoolId, 100, "PoolId");
        var mode = poolId is not null || requested.Count > 1 ? AgentWaitModes.Pool : AgentWaitModes.Single;
        var inactivity = Math.Clamp(rq.InactivitySeconds ?? 0, 0, 86_400);
        var maxDeadline = Math.Max(1, _options.WaitMaxDeadlineHours) * 3600;
        var deadline = rq.DeadlineSeconds is { } seconds && seconds > 0
            ? Math.Min(seconds, maxDeadline)
            : Math.Min(Math.Max(1, _options.WaitDefaultDeadlineHours) * 3600, maxDeadline);
        var clientKind = ClientKind(rq.ClientKind);
        var explicitKey = Bounded(rq.IdempotencyKey, 200, "IdempotencyKey");

        try
        {
            await using var conn = await _factory.OpenAsync(ct);
            var members = new List<AgentWaitMemberRow>(requested.Count);
            var now = _coordinator.Now;
            for (var index = 0; index < requested.Count; index++)
            {
                var item = requested[index];
                var session = await _sessions.GetByInternalIdAsync(conn, item.InternalSessionId, ct);
                if (session is null ||
                    !string.Equals(session.OwnerUserId, CurrentOwner, StringComparison.OrdinalIgnoreCase))
                    throw new AgentException(AgentErrorCodes.SessionNotFound, "La sesion no existe.");

                long anchor;
                if (item.TurnRef is not null)
                    anchor = await _waits.ResolveTurnSeqAsync(conn, null, item.InternalSessionId, item.TurnRef, ct)
                        ?? throw new AgentException(AgentErrorCodes.Validation,
                            "TurnRef no corresponde a un envio persistido de esa sesion.");
                else
                    anchor = item.AfterSeq ?? throw new AgentException(AgentErrorCodes.Validation,
                        "Cada miembro necesita AfterSeq (lastSeq de start/send) o TurnRef.");

                members.Add(new AgentWaitMemberRow
                {
                    MemberId = item.MemberId,
                    Ordinal = index,
                    InternalSessionId = item.InternalSessionId,
                    TurnRef = item.TurnRef,
                    AnchorSeq = anchor,
                    LastObservedSeq = anchor,
                    State = AgentWaitMemberStates.Pending,
                    LastProgressAt = now,
                    UpdatedAt = now
                });
            }

            var requestHash = RequestHash(mode, poolId, inactivity, members);
            var key = explicitKey ?? "auto:" + requestHash;
            var existing = await _waits.GetByIdempotencyKeyAsync(conn, null, CurrentOwner, key, ct);
            if (existing is not null) return await ReplayAsync(conn, existing, requestHash, ct);

            var wait = new AgentWaitRow
            {
                WaitId = Guid.NewGuid().ToString("N"),
                OwnerUserId = CurrentOwner,
                IdempotencyKey = key,
                RequestHash = requestHash,
                Mode = mode,
                PoolId = poolId,
                ClientKind = clientKind,
                Status = AgentWaitStatuses.Active,
                InactivitySeconds = inactivity,
                CreatedAt = now,
                UpdatedAt = now,
                ExpiresAt = now.AddSeconds(deadline)
            };
            foreach (var member in members) member.WaitId = wait.WaitId;

            await using (var tx = (DbTransaction)await conn.BeginTransactionAsync(ct))
            {
                try
                {
                    var open = await _waits.CountOpenByOwnerAsync(conn, tx, CurrentOwner, ct);
                    if (open >= Math.Max(1, _options.WaitMaxOpenPerOwner))
                        throw new AgentException(AgentErrorCodes.WaitQuota,
                            $"Hay {open} esperas abiertas para este propietario; cancela o deja terminar alguna.");
                    await _waits.InsertAsync(conn, tx, wait, members, ct);
                    await tx.CommitAsync(ct);
                }
                catch (DbException ex) when (AgentDbErrors.IsDuplicate(ex))
                {
                    // Dos registros iguales a la vez: gana el primero y este devuelve su espera.
                    await tx.RollbackAsync(CancellationToken.None);
                    var winner = await _waits.GetByIdempotencyKeyAsync(conn, null, CurrentOwner, key, ct)
                        ?? throw new AgentException(AgentErrorCodes.WaitConflict, "La espera cambio durante el registro.");
                    return await ReplayAsync(conn, winner, requestHash, ct);
                }
                catch
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    throw;
                }
            }

            _logger.LogInformation(
                "Espera durable {Wait} registrada: modo={Mode} miembros={Members} cliente={Client}.",
                wait.WaitId, wait.Mode, members.Count, clientKind ?? "-");
            await EvaluateBestEffortAsync(wait.WaitId, ct);
            return new RegisterAgentWaitRs { Wait = await SnapshotAsync(conn, wait.WaitId, ct), Created = true };
        }
        catch (Exception ex) when (AgentWaitCoordinator.IsMissingTable(ex))
        {
            throw Unavailable(ex);
        }
    }

    /// <summary>
    /// Estado, miembros y eventos posteriores a AfterEventId. Reevalua antes de leer para que una
    /// lectura no dependa de la cadencia del worker; leer nunca consume eventos.
    /// </summary>
    public async Task<GetAgentWaitResultRs> GetResultAsync(GetAgentWaitResultRq rq, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rq);
        var waitId = RequiredWaitId(rq.WaitId);
        var after = Math.Max(0, rq.AfterEventId);
        var max = Math.Clamp(rq.MaxEvents <= 0 ? 100 : rq.MaxEvents, 1, MaxEventsPerRead);
        try
        {
            await using var conn = await _factory.OpenAsync(ct);
            var wait = await RequireOwnedAsync(conn, waitId, ct);
            if (wait.CompletedAt is null) await EvaluateBestEffortAsync(waitId, ct);

            var events = await _waits.ListEventsAsync(conn, waitId, after, max + 1, ct);
            var hasMore = events.Count > max;
            if (hasMore) events.RemoveAt(events.Count - 1);
            return new GetAgentWaitResultRs
            {
                Wait = await SnapshotAsync(conn, waitId, ct),
                Events = events.Select(ToData).ToList(),
                NextEventId = events.Count > 0 ? events[^1].EventId : after,
                HasMoreEvents = hasMore
            };
        }
        catch (Exception ex) when (AgentWaitCoordinator.IsMissingTable(ex))
        {
            throw Unavailable(ex);
        }
    }

    /// <summary>Deja de observar. Las sesiones siguen exactamente como estaban.</summary>
    public async Task<CancelAgentWaitRs> CancelAsync(CancelAgentWaitRq rq, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rq);
        var waitId = RequiredWaitId(rq.WaitId);
        try
        {
            await using var conn = await _factory.OpenAsync(ct);
            await RequireOwnedAsync(conn, waitId, ct);
            bool cancelled;
            await using (var tx = (DbTransaction)await conn.BeginTransactionAsync(ct))
            {
                try
                {
                    var wait = await _waits.GetAsync(conn, tx, waitId, lockRow: true, ct)
                        ?? throw new AgentException(AgentErrorCodes.WaitNotFound, "La espera no existe.");
                    cancelled = wait.CompletedAt is null;
                    if (cancelled)
                    {
                        var now = _coordinator.Now;
                        wait.Status = AgentWaitStatuses.Cancelled;
                        wait.CompletedAt = now;
                        wait.UpdatedAt = now;
                        wait.PurgeAfter = now + _coordinator.Retention;
                        await _waits.UpdateWaitAsync(conn, tx, wait, ct);
                    }
                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    throw;
                }
            }

            return new CancelAgentWaitRs { Wait = await SnapshotAsync(conn, waitId, ct), Cancelled = cancelled };
        }
        catch (Exception ex) when (AgentWaitCoordinator.IsMissingTable(ex))
        {
            throw Unavailable(ex);
        }
    }

    private async Task<RegisterAgentWaitRs> ReplayAsync(DbConnection conn, AgentWaitRow existing, string requestHash,
        CancellationToken ct)
    {
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            throw new AgentException(AgentErrorCodes.WaitConflict,
                "Esa idempotencyKey ya registro otra espera con miembros o anclas distintos.");
        if (existing.CompletedAt is null) await EvaluateBestEffortAsync(existing.WaitId, ct);
        return new RegisterAgentWaitRs { Wait = await SnapshotAsync(conn, existing.WaitId, ct), Created = false };
    }

    private async Task<AgentWaitRow> RequireOwnedAsync(DbConnection conn, string waitId, CancellationToken ct)
    {
        var wait = await _waits.GetAsync(conn, null, waitId, lockRow: false, ct);
        return wait is not null && string.Equals(wait.OwnerUserId, CurrentOwner, StringComparison.OrdinalIgnoreCase)
            ? wait
            : throw new AgentException(AgentErrorCodes.WaitNotFound, "La espera no existe.");
    }

    // La lectura nunca falla por la evaluacion: con un deadlock o una conexion rota se devuelve lo ya
    // persistido y el worker lo repite en su siguiente vuelta.
    private async Task EvaluateBestEffortAsync(string waitId, CancellationToken ct)
    {
        try
        {
            await _coordinator.EvaluateAsync(waitId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !AgentWaitCoordinator.IsMissingTable(ex))
        {
            _logger.LogWarning(ex, "Evaluacion de la espera {Wait} aplazada al worker.", waitId);
        }
    }

    private async Task<AgentWaitData> SnapshotAsync(DbConnection conn, string waitId, CancellationToken ct)
    {
        var wait = await _waits.GetAsync(conn, null, waitId, lockRow: false, ct)
            ?? throw new AgentException(AgentErrorCodes.WaitNotFound, "La espera no existe.");
        var members = await _waits.ListMembersAsync(conn, null, waitId, ct);
        return ToData(wait, members);
    }

    internal static AgentWaitData ToData(AgentWaitRow wait, IReadOnlyList<AgentWaitMemberRow> members) => new()
    {
        WaitId = wait.WaitId,
        Mode = wait.Mode,
        PoolId = wait.PoolId,
        Status = wait.Status,
        LastEventId = wait.LastEventId,
        InactivitySeconds = wait.InactivitySeconds,
        CreatedAt = wait.CreatedAt,
        UpdatedAt = wait.UpdatedAt,
        ExpiresAt = wait.ExpiresAt,
        CompletedAt = wait.CompletedAt,
        IsTerminal = AgentWaitStatuses.IsTerminal(wait.Status),
        WaitingForInput = members.Any(member => member.State == AgentWaitMemberStates.WaitingForInput),
        Members = members.Select(member => new AgentWaitMemberData
        {
            MemberId = member.MemberId,
            InternalSessionId = member.InternalSessionId,
            TurnRef = member.TurnRef,
            AnchorSeq = member.AnchorSeq,
            LastObservedSeq = member.LastObservedSeq,
            ProgressSeen = member.ProgressSeen,
            State = member.State,
            SessionStatus = member.LastStatus is { } status ? (SessionStatus)status : null,
            WaitingQuestionIds = [.. AgentWaitEvaluator.SplitQuestions(member.WaitingQuestionIds)],
            Inactive = member.Inactive,
            LastProgressAt = member.LastProgressAt,
            ResolvedAt = member.ResolvedAt
        }).ToList()
    };

    private static AgentWaitEventData ToData(AgentWaitEventRow row) => new()
    {
        EventId = row.EventId,
        MemberId = row.MemberId,
        InternalSessionId = row.InternalSessionId,
        Type = row.Type,
        SessionStatus = row.SessionStatus is { } status ? (SessionStatus)status : null,
        SourceSeq = row.SourceSeq,
        QuestionRequestId = row.QuestionRequestId,
        Detail = row.Detail,
        CreatedAt = row.CreatedAt
    };

    private sealed record RequestedMember(string MemberId, string InternalSessionId, long? AfterSeq, string? TurnRef);

    private List<RequestedMember> NormalizeMembers(IReadOnlyList<AgentWaitMemberRq>? members)
    {
        var limit = Math.Clamp(_options.WaitMaxMembers, 1, 64);
        if (members is null || members.Count == 0 || members.Count > limit)
            throw new AgentException(AgentErrorCodes.Validation, $"Una espera necesita entre 1 y {limit} miembros.");

        var memberIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<RequestedMember>(members.Count);
        foreach (var member in members)
        {
            var sessionId = Bounded(member?.InternalSessionId, 50, "InternalSessionId")
                ?? throw new AgentException(AgentErrorCodes.Validation, "Cada miembro necesita InternalSessionId.");
            var memberId = Bounded(member!.MemberId, 100, "MemberId") ?? sessionId;
            var turnRef = Bounded(member.TurnRef, 200, "TurnRef");
            if (turnRef is not null && !AgentTurnRefs.IsValid(turnRef))
                throw new AgentException(AgentErrorCodes.Validation, "TurnRef no tiene el formato de un envio de Owl.");
            if (member.AfterSeq is < 0)
                throw new AgentException(AgentErrorCodes.Validation, "AfterSeq no puede ser negativo.");
            if (!memberIds.Add(memberId))
                throw new AgentException(AgentErrorCodes.Validation, $"MemberId '{memberId}' repetido.");
            if (!sessionIds.Add(sessionId))
                throw new AgentException(AgentErrorCodes.Validation, $"La sesion '{sessionId}' aparece dos veces.");
            result.Add(new RequestedMember(memberId, sessionId, member.AfterSeq, turnRef));
        }

        return result;
    }

    // Identidad del registro: lo que decide QUE se observa. Plazo y etiqueta de cliente no cuentan.
    private static string RequestHash(string mode, string? poolId, int inactivity, IReadOnlyList<AgentWaitMemberRow> members)
    {
        var text = new StringBuilder()
            .Append(mode).Append('|').Append(poolId).Append('|').Append(inactivity);
        foreach (var member in members)
            text.Append('|').Append(member.MemberId).Append(',').Append(member.InternalSessionId)
                .Append(',').Append(member.AnchorSeq).Append(',').Append(member.TurnRef);
        return AgentTurnRefs.Hash(text.ToString());
    }

    private static string RequiredWaitId(string? waitId) =>
        Bounded(waitId, 50, "WaitId") ?? throw new AgentException(AgentErrorCodes.Validation, "WaitId es obligatorio.");

    private static string? Bounded(string? value, int max, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max
            ? trimmed
            : throw new AgentException(AgentErrorCodes.Validation, $"{name} supera {max} caracteres.");
    }

    // Solo diagnostico: se guarda saneado y nunca decide permisos.
    private static string? ClientKind(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().ToLowerInvariant();
        return trimmed.Length <= 40 && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? trimmed
            : null;
    }

    private static AgentException Unavailable(Exception inner) => new(AgentErrorCodes.WaitsUnavailable,
        "Las esperas durables requieren la migracion 117 (owl.AgentWait) en la base de datos.", retryable: false, inner);
}
