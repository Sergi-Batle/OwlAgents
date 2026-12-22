using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Services.Agents;

/// <summary>
/// Lo que el coordinador leyo de una sesion en una vuelta. <c>Status</c> nulo = la sesion ya no existe
/// o no es del propietario de la espera. <c>MaxSeq</c>/<c>ProgressSeq</c> son posteriores al
/// checkpoint del miembro (<c>LastObservedSeq</c>); <c>ProgressSeq</c> excluye la burbuja del usuario.
/// </summary>
public sealed record AgentWaitObservation(
    SessionStatus? Status,
    long? MaxSeq,
    long? ProgressSeq,
    IReadOnlyList<string> PendingQuestionIds);

/// <summary>Transicion derivada; <c>Discriminator</c> forma la clave de dedup con miembro y tipo.</summary>
public sealed record AgentWaitTransition(
    string Type,
    long? SourceSeq,
    SessionStatus? Status,
    string? QuestionRequestId,
    string? Detail,
    string Discriminator);

/// <summary>
/// Reglas de transicion de un miembro de una espera durable, sin SQL. Reproduce la semantica de
/// <c>owl_agent_wait(requireProgress=true)</c> pero con el progreso persistido:
/// <list type="bullet">
/// <item>Idle/Completed solo cierran el turno si hubo progreso de agente POSTERIOR al ancla: un Idle
/// previo al turno nunca completa una espera nueva.</item>
/// <item>Stopped/Failed cierran de inmediato. Unknown (maquina offline) sigue esperando.</item>
/// <item>Una pregunta nativa pendiente es <c>waiting_for_input</c>, no un fin de turno; al contestarse
/// el miembro vuelve a <c>running</c> sin ningun send.</item>
/// <item><c>inactive</c> es diagnostico: no cierra el miembro ni toca la sesion.</item>
/// </list>
/// Muta el miembro (checkpoint) y devuelve las transiciones nuevas en orden.
/// </summary>
public static class AgentWaitEvaluator
{
    public const int MaxStoredQuestionIds = 20;

    public static IReadOnlyList<AgentWaitTransition> Evaluate(AgentWaitMemberRow member,
        AgentWaitObservation observation, DateTime now, int inactivitySeconds, TimeSpan progressEventInterval)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(observation);
        var events = new List<AgentWaitTransition>();
        if (AgentWaitMemberStates.IsTerminal(member.State)) return events;

        if (observation.Status is not { } status)
        {
            member.State = AgentWaitMemberStates.Failed;
            member.ResolvedAt = now;
            member.Inactive = false;
            member.WaitingQuestionIds = null;
            events.Add(new AgentWaitTransition(AgentWaitEventTypes.Failed, member.LastObservedSeq, null, null,
                "session_unavailable", "terminal"));
            return events;
        }

        var statusChanged = member.LastStatus != (int)status;
        member.LastStatus = (int)status;
        if (observation.MaxSeq is { } max && max > member.LastObservedSeq) member.LastObservedSeq = max;

        var newProgress = observation.ProgressSeq is { } progress && progress > member.AnchorSeq &&
                          progress > (member.LastProgressSeq ?? long.MinValue);
        if (newProgress)
        {
            member.ProgressSeen = true;
            member.LastProgressSeq = observation.ProgressSeq;
            member.LastProgressAt = now;
            member.Inactive = false;
        }
        else if (statusChanged && !IsResting(status))
        {
            // Un cambio de estado activo tambien es actividad (misma regla que la espera legacy).
            member.LastProgressAt = now;
            member.Inactive = false;
        }

        if (member.State == AgentWaitMemberStates.Pending &&
            (member.ProgressSeen || status is SessionStatus.Running))
        {
            member.State = AgentWaitMemberStates.Running;
            events.Add(new AgentWaitTransition(AgentWaitEventTypes.Started, member.LastProgressSeq, status,
                null, null, "started"));
        }

        if (newProgress && (member.LastProgressEventAt is null ||
            (progressEventInterval > TimeSpan.Zero && now - member.LastProgressEventAt.Value >= progressEventInterval)))
        {
            member.LastProgressEventAt = now;
            events.Add(new AgentWaitTransition(AgentWaitEventTypes.Progressed, member.LastProgressSeq, status,
                null, null, $"progressed:{member.LastProgressSeq}"));
        }

        if (status is SessionStatus.Stopped or SessionStatus.Failed)
        {
            member.State = status == SessionStatus.Stopped ? AgentWaitMemberStates.Stopped : AgentWaitMemberStates.Failed;
            member.ResolvedAt = now;
            member.Inactive = false;
            member.WaitingQuestionIds = null;
            events.Add(new AgentWaitTransition(
                status == SessionStatus.Stopped ? AgentWaitEventTypes.Stopped : AgentWaitEventTypes.Failed,
                member.LastObservedSeq, status, null, member.ProgressSeen ? null : "before_progress", "terminal"));
            return events;
        }

        var previousQuestions = SplitQuestions(member.WaitingQuestionIds);
        var pending = observation.PendingQuestionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxStoredQuestionIds)
            .ToList();
        if (pending.Count > 0)
        {
            foreach (var questionId in pending.Where(id => !previousQuestions.Contains(id, StringComparer.Ordinal)))
                events.Add(new AgentWaitTransition(AgentWaitEventTypes.WaitingForInput, member.LastObservedSeq, status,
                    questionId, null, "question:" + questionId));
            if (member.State != AgentWaitMemberStates.WaitingForInput) member.Inactive = false;
            member.State = AgentWaitMemberStates.WaitingForInput;
            member.WaitingQuestionIds = string.Join(',', pending);
            // La pausa por pregunta no es silencio del agente: el reloj de inactividad se para aqui.
            member.LastProgressAt = now;
            return events;
        }

        if (member.State == AgentWaitMemberStates.WaitingForInput)
        {
            var last = previousQuestions.LastOrDefault();
            member.State = AgentWaitMemberStates.Running;
            member.WaitingQuestionIds = null;
            member.LastProgressAt = now;
            events.Add(new AgentWaitTransition(AgentWaitEventTypes.Resumed, member.LastObservedSeq, status,
                last, null, "resumed:" + (last ?? "none")));
        }

        if (IsResting(status) && member.ProgressSeen)
        {
            member.State = AgentWaitMemberStates.Completed;
            member.ResolvedAt = now;
            member.Inactive = false;
            events.Add(new AgentWaitTransition(AgentWaitEventTypes.Completed, member.LastObservedSeq, status,
                null, null, "terminal"));
            return events;
        }

        if (inactivitySeconds > 0 && !member.Inactive &&
            now - member.LastProgressAt >= TimeSpan.FromSeconds(inactivitySeconds))
        {
            member.Inactive = true;
            events.Add(new AgentWaitTransition(AgentWaitEventTypes.Inactive, member.LastProgressSeq ?? member.AnchorSeq,
                status, null, null, $"inactive:{member.LastProgressAt.Ticks}"));
        }

        return events;
    }

    /// <summary>
    /// Estado agregado: cerrada si todos los miembros terminaron o vencio el plazo; si no, pregunta
    /// pendiente o activa. Devuelve true si la espera se cierra en esta vuelta.
    /// </summary>
    public static bool ResolveWaitStatus(AgentWaitRow wait, IReadOnlyList<AgentWaitMemberRow> members,
        DateTime now, TimeSpan retention)
    {
        if (wait.CompletedAt is not null) return false;
        string status;
        if (members.Count == 0 || members.All(member => AgentWaitMemberStates.IsTerminal(member.State)))
            status = AgentWaitStatuses.Completed;
        else if (now >= wait.ExpiresAt)
            status = AgentWaitStatuses.Expired;
        else
            status = members.Any(member => member.State == AgentWaitMemberStates.WaitingForInput)
                ? AgentWaitStatuses.WaitingForInput
                : AgentWaitStatuses.Active;

        wait.Status = status;
        if (!AgentWaitStatuses.IsTerminal(status)) return false;
        wait.CompletedAt = now;
        wait.PurgeAfter = now + retention;
        return true;
    }

    public static IReadOnlyList<string> SplitQuestions(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsResting(SessionStatus status) => status is SessionStatus.Idle or SessionStatus.Completed;
}
