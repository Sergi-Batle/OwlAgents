using System.Globalization;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Core.Services;

public sealed partial class OwlAgentService
{
    // ---- espera ----

    private sealed record WaitOutcome(
        List<SessionOutputData> Rows,
        AgentSessionData? Session,
        long LastSeq,
        SessionUsageData? Usage,
        bool TimedOut,
        bool Inactive,
        bool WaitingForInput = false,
        IReadOnlyList<AgentQuestionData>? PendingQuestions = null,
        bool HasMore = false,
        bool ResponseLimitReached = false);

    internal static bool IsWaitingForInput(GetSessionOutputRs response) =>
        response.WaitingForInput || (response.PendingQuestions?.Count ?? 0) > 0;

    /// <summary>
    /// Espera al fin del turno leyendo la salida incremental.
    ///
    /// <paramref name="requireProgress"/> resuelve la carrera de un turno recien mandado: la sesion
    /// sigue marcada <c>Idle</c> hasta que el manager la mueve a <c>Running</c>, asi que aceptar el
    /// primer <c>Idle</c> devolveria antes de que el agente empiece. No hace falta adivinar un
    /// margen de tiempo: el Business persiste la burbuja del mensaje del usuario en la MISMA
    /// transaccion que el envio y antes de despachar. Esa burbuja no cuenta: la senal de que el
    /// turno empezo es una fila nueva de CUALQUIER OTRO stream. Running/Queued por si solos
    /// no prueban progreso: un reconcile puede volver a Idle antes de ejecutar el prompt. Un
    /// <c>output --wait</c> sobre una sesion ya parada, en cambio, no pidio ningun turno y pasa
    /// false para volver en el acto.
    /// </summary>
    private async Task<WaitOutcome> WaitAsync(
        string sessionId,
        long afterSeq,
        AgentWaitOptions wait,
        Action<string>? onDelta,
        bool requireProgress,
        CancellationToken cancellationToken)
    {
        var timeout = wait.Timeout ?? options.AgentWaitTimeout;
        var inactivityTimeout = wait.InactivityTimeout is { } inactivity && inactivity > TimeSpan.Zero
            ? inactivity
            : (TimeSpan?)null;
        var filter = AgentTranscript.NormalizeStream(wait.Stream);
        var startedAt = DateTime.UtcNow;
        var deadline = startedAt + timeout;

        var buffer = new AgentOutputBuffer(afterSeq, filter, options.AgentOutputMaxBytes, options.AgentOutputMaxRows);
        var rows = buffer.Rows;
        var cursor = afterSeq;
        AgentSessionData? session = null;
        SessionUsageData? usage = null;
        AgentSessionStatus? lastStatus = null;
        var sawProgress = false;
        var lastProgressAt = startedAt;

        while (true)
        {
            var response = await ReadOutputAsync(sessionId, cursor, 500, cancellationToken,
                lightweight: session is not null, knownUsageThroughSeq: session?.LastSeq);
            if (response.Session is null)
                throw new InvalidOperationException($"Session '{sessionId}' does not exist.");
            session = response.Session is { } fresh && session is { } previous
                ? fresh with { Prompt = previous.Prompt, Metadata = previous.Metadata }
                : response.Session ?? session;
            usage = response.UsageSummary ?? usage;
            var observedAt = DateTime.UtcNow;

            var batch = response.Output ?? [];
            if (batch.Count > 0)
            {
                var hasAgentProgress = batch.Any(row =>
                    row.Seq > afterSeq &&
                    !string.Equals(row.Stream, UserStream, StringComparison.OrdinalIgnoreCase));
                if (hasAgentProgress)
                {
                    sawProgress = true;
                    lastProgressAt = observedAt;
                }
                var accepted = buffer.Accept(batch);
                cursor = buffer.Cursor;
                Emit(onDelta, accepted, filter);
            }

            if (!buffer.LimitReached && response.LastSeq > cursor)
            {
                buffer.Advance(response.LastSeq);
                cursor = response.LastSeq;
            }

            if (session is null)
            {
                // Sesion inexistente: la API responde Session = null y salida vacia, no un error.
                throw new InvalidOperationException($"Session '{sessionId}' does not exist.");
            }

            if (buffer.LimitReached)
                return new WaitOutcome(rows, session, cursor, usage, TimedOut: false, Inactive: false,
                    WaitingForInput: IsWaitingForInput(response), PendingQuestions: response.PendingQuestions,
                    HasMore: true, ResponseLimitReached: true);

            // LastSeq on the envelope belongs to this page; the session checkpoint may be ahead.
            // Drain available pages before interpreting a resting state as the end of the turn.
            var hasPendingOutput = batch.Count > 0 && cursor < session.LastSeq;
            var hardStop = session.Status is AgentSessionStatus.Stopped or AgentSessionStatus.Failed;
            if (IsWaitingForInput(response) && !hardStop)
            {
                // La pregunta no es Idle ni fin de turno. El padre debe contestar y volver a esperar.
                return new WaitOutcome(
                    rows, session, cursor, usage, TimedOut: false, Inactive: false,
                    WaitingForInput: true, PendingQuestions: response.PendingQuestions);
            }

            if (!TerminalStates.Contains(session.Status))
            {
                if (lastStatus != session.Status)
                {
                    lastProgressAt = observedAt;
                }
            }
            else if (!hasPendingOutput &&
                     (!RestingStates.Contains(session.Status) || sawProgress || !requireProgress))
            {
                // Los estados de reposo entre turnos son ambiguos: pueden ser los de ANTES del turno
                // que se acaba de pedir. Stopped y Failed no lo son nunca, asi que cortan la espera
                // de inmediato.
                return new WaitOutcome(
                    rows, session, cursor, usage, TimedOut: false, Inactive: false);
            }
            lastStatus = session.Status;

            if (observedAt >= deadline)
            {
                return new WaitOutcome(
                    rows, session, cursor, usage, TimedOut: true, Inactive: false);
            }

            if (inactivityTimeout is { } inactiveAfter &&
                observedAt - lastProgressAt >= inactiveAfter)
            {
                // Inactividad es solo una razon para devolver el control al padre. La sesion sigue
                // viva, incluso si sigue en un Idle ambiguo sin salida. Un estado activo sin filas
                // nuevas tambien debe poder devolver el control, sin contar como fin de turno.
                return new WaitOutcome(
                    rows, session, cursor, usage, TimedOut: false, Inactive: true);
            }

            if (!hasPendingOutput)
                await Task.Delay(options.AgentPollInterval, cancellationToken);
        }
    }

    /// <summary>
    /// Empuja el texto segun llega. Se emiten los Chunk crudos porque son append-only; solo un
    /// <c>rewrite</c> sustituye lo anterior, y ahi se corta la linea para que se vea el reemplazo.
    /// </summary>
    private static void Emit(
        Action<string>? onDelta, IReadOnlyList<SessionOutputData> batch, string? filter)
    {
        if (onDelta is null)
        {
            return;
        }

        foreach (var row in batch.OrderBy(row => row.Seq))
        {
            var stream = string.IsNullOrWhiteSpace(row.Stream) ? AgentTranscript.DefaultStream : row.Stream.Trim();
            if (filter is not null && !string.Equals(stream, filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rewrite = string.Equals(row.Phase, "rewrite", StringComparison.OrdinalIgnoreCase);
            var sealedRow = rewrite || string.Equals(row.Phase, "final", StringComparison.OrdinalIgnoreCase);
            var text = rewrite ? "\n" + row.Chunk : row.Chunk;
            if (text.Length > 0)
            {
                onDelta(text);
            }

            if (sealedRow)
            {
                onDelta("\n");
            }
        }
    }

    private Task<GetSessionOutputRs> ReadOutputAsync(
        string sessionId, long afterSeq, int maxLines, CancellationToken cancellationToken,
        bool lightweight = false, long? knownUsageThroughSeq = null) =>
        api.PostAsync<GetSessionOutputRq, GetSessionOutputRs>(
            $"{Agents}/sessions/output",
            new GetSessionOutputRq
            {
                InternalSessionId = sessionId,
                AfterSeq = afterSeq,
                MaxLines = maxLines,
                IncludeSessionDetails = lightweight ? false : null,
                KnownUsageThroughSeq = knownUsageThroughSeq
            },
            cancellationToken);
}
