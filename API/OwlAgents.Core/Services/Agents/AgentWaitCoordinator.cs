using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Services.Agents;

/// <summary>
/// Observador de esperas durables. Deriva los eventos de cada miembro de lo que ya esta persistido
/// (estado de owl.AgentSession, salida y dedup) y de las preguntas nativas vivas en este proceso. Es
/// la fuente de los eventos; no arranca, no manda y no para sesiones, y que un cliente HTTP corte su
/// peticion no le afecta.
///
/// Cada evaluacion bloquea la fila de la espera (UPDLOCK): el worker y una peticion de resultado, o
/// dos instancias de la API, se serializan sin asignar dos veces el mismo EventId. Los checkpoints de
/// los miembros viven en SQL, asi que tras un reinicio la siguiente vuelta sigue donde se quedo.
/// </summary>
public sealed class AgentWaitCoordinator
{
    // Invalid object name: la migracion 117 no esta aplicada.
    internal const int MissingObjectError = 208;

    private readonly IAgentDbConnectionFactory _factory;
    private readonly AgentWaitDatabase _waits;
    private readonly AgentRuntimeOptions _options;
    private readonly ILogger<AgentWaitCoordinator> _logger;
    private readonly IAgentQuestionCoordinator? _questions;
    private readonly TimeProvider _clock;

    public AgentWaitCoordinator(IAgentDbConnectionFactory factory, AgentWaitDatabase waits,
        IOptions<AgentRuntimeOptions> options, ILogger<AgentWaitCoordinator> logger,
        IAgentQuestionCoordinator? questions = null, TimeProvider? clock = null)
    {
        _factory = factory;
        _waits = waits;
        _options = options.Value;
        _logger = logger;
        _questions = questions;
        _clock = clock ?? TimeProvider.System;
    }

    internal DateTime Now => _clock.GetUtcNow().UtcDateTime;

    internal TimeSpan Retention => TimeSpan.FromDays(Math.Max(1, _options.WaitRetentionDays));

    /// <summary>Evalua una espera abierta y persiste sus transiciones. Devuelve la fila resultante.</summary>
    public async Task<AgentWaitRow?> EvaluateAsync(string waitId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var wait = await _waits.GetAsync(conn, tx, waitId, lockRow: true, ct);
            if (wait is null || wait.CompletedAt is not null)
            {
                await tx.CommitAsync(ct);
                return wait;
            }

            var now = Now;
            var progressInterval = TimeSpan.FromSeconds(Math.Max(0, _options.WaitProgressEventSeconds));
            var members = await _waits.ListMembersAsync(conn, tx, waitId, ct);
            var nextEventId = wait.LastEventId;
            foreach (var member in members)
            {
                if (AgentWaitMemberStates.IsTerminal(member.State)) continue;
                var before = member.Clone();
                var observation = await ObserveAsync(conn, tx, wait, member, ct);
                var transitions = AgentWaitEvaluator.Evaluate(member, observation, now,
                    wait.InactivitySeconds, progressInterval);
                foreach (var transition in transitions)
                {
                    var inserted = await _waits.InsertEventAsync(conn, tx, new AgentWaitEventRow
                    {
                        WaitId = wait.WaitId,
                        EventId = nextEventId + 1,
                        MemberId = member.MemberId,
                        InternalSessionId = member.InternalSessionId,
                        Type = transition.Type,
                        SessionStatus = transition.Status is { } status ? (int)status : null,
                        SourceSeq = transition.SourceSeq,
                        QuestionRequestId = transition.QuestionRequestId,
                        Detail = transition.Detail,
                        DedupKey = DedupKey(member.MemberId, transition),
                        CreatedAt = now
                    }, ct);
                    if (inserted) nextEventId++;
                }

                if (!member.SameCheckpoint(before))
                {
                    member.UpdatedAt = now;
                    await _waits.UpdateMemberAsync(conn, tx, member, ct);
                }
            }

            var closed = AgentWaitEvaluator.ResolveWaitStatus(wait, members, now, Retention);
            if (closed)
                _logger.LogInformation("Espera durable {Wait} cerrada como {Status} ({Members} miembros).",
                    wait.WaitId, wait.Status, members.Count);
            if (nextEventId != wait.LastEventId || closed) wait.UpdatedAt = now;
            wait.LastEventId = nextEventId;
            wait.LastEvaluatedAt = now;
            await _waits.UpdateWaitAsync(conn, tx, wait, ct);
            await tx.CommitAsync(ct);
            return wait;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Una vuelta del worker: evalua un lote de esperas abiertas (limite global, las menos recientes
    /// primero) y purga las cerradas fuera de retencion. Devuelve cuantas evaluo.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        List<string> due;
        await using (var conn = await _factory.OpenAsync(ct))
            due = await _waits.ListOpenWaitIdsAsync(conn, Math.Clamp(_options.WaitCoordinatorBatchSize, 1, 5000), ct);

        foreach (var waitId in due)
        {
            try
            {
                await EvaluateAsync(waitId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsMissingTable(ex))
            {
                // Una espera que falla (deadlock, conexion) no frena al resto: la siguiente vuelta repite.
                _logger.LogWarning(ex, "No se pudo evaluar la espera durable {Wait}; se reintenta.", waitId);
            }
        }

        await using (var conn = await _factory.OpenAsync(ct))
        {
            var purged = await _waits.PurgeAsync(conn, Now, 500, ct);
            if (purged > 0) _logger.LogInformation("Purgadas {Count} esperas durables fuera de retencion.", purged);
        }

        return due.Count;
    }

    public static bool IsMissingTable(Exception exception) =>
        exception is SqlException { Number: MissingObjectError } ||
        exception.InnerException is SqlException { Number: MissingObjectError };

    private async Task<AgentWaitObservation> ObserveAsync(DbConnection conn, DbTransaction tx, AgentWaitRow wait,
        AgentWaitMemberRow member, CancellationToken ct)
    {
        var session = await _waits.ProbeSessionAsync(conn, tx, member.InternalSessionId, ct);
        // El propietario se valida en CADA evaluacion, no solo al registrar.
        if (session is null ||
            !string.Equals(session.OwnerUserId, wait.OwnerUserId, StringComparison.OrdinalIgnoreCase))
            return new AgentWaitObservation(null, null, null, []);

        var output = await _waits.ProbeOutputAsync(conn, tx, member.InternalSessionId,
            member.LastObservedSeq, session.LastSeq, ct);
        var questions = _questions?.List(member.InternalSessionId, includeResolved: false)
            .Where(question => string.Equals(question.State, AgentQuestionStates.Pending, StringComparison.OrdinalIgnoreCase))
            .Select(question => question.QuestionRequestId)
            .ToList() ?? [];
        return new AgentWaitObservation((SessionStatus)session.Status, output.MaxSeq, output.ProgressSeq, questions);
    }

    private static string DedupKey(string memberId, AgentWaitTransition transition)
    {
        var key = $"{memberId}:{transition.Type}:{transition.Discriminator}";
        return key.Length <= 200 ? key : "h:" + AgentTurnRefs.Hash(key);
    }
}
