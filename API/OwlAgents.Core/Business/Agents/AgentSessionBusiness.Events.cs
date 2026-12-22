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

public sealed partial class AgentSessionBusiness
{
    public async Task OnSessionOutputAsync(SessionOutputEvent evt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(evt.InternalSessionId)) return;
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var phase = string.IsNullOrWhiteSpace(evt.Phase) ? "final" : evt.Phase.Trim();
            await _sessions.AppendOutputAsync(conn, tx, evt.InternalSessionId, ResolveOutputEventId(evt),
                string.IsNullOrWhiteSpace(evt.Stream) ? "agent" : evt.Stream, evt.Chunk ?? "",
                evt.Ts == default ? DateTime.UtcNow : evt.Ts, ct,
                messageId: ResolveOutputMessageId(evt),
                phase: phase,
                title: evt.Title,
                detail: evt.Detail);
            // Las filas 'part' llegan a ritmo de streaming: podar en cada una costaria un GROUP BY
            // sobre toda la salida por token. Se poda al cerrar el mensaje (final/rewrite/legacy).
            if (!string.Equals(phase, "part", StringComparison.OrdinalIgnoreCase))
                await PruneIfNeededAsync(conn, tx, evt.InternalSessionId, ct);
            await tx.CommitAsync(ct);
            _outputSignal.Pulse(evt.InternalSessionId);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    /// <summary>Persiste un snapshot de uso emitido por un runtime y notifica sin bloquearlo.</summary>
    public async Task PublishSessionUsageAsync(SessionUsageChangedEvent evt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(evt.InternalSessionId)) return;

        if (evt.CounterKind is not ("delta" or "snapshot" or "context"))
            throw new InvalidOperationException("CounterKind debe ser delta, snapshot o context.");
        if (evt.CostCounterKind is not (null or "delta" or "snapshot"))
            throw new InvalidOperationException("CostCounterKind debe ser delta o snapshot.");
        if (evt.EventId is not null && string.IsNullOrWhiteSpace(evt.Source))
            throw new InvalidOperationException("Un EventId requiere Source.");
        var usage = new SessionUsageData
        {
            InternalSessionId = evt.InternalSessionId.Trim(),
            ProviderTurnId = Trimmed(evt.ProviderTurnId),
            CounterKind = evt.CounterKind, Source = Trimmed(evt.Source),
            CostCounterKind = evt.CostCounterKind,
            ObservedAt = evt.ObservedAt, EventId = Trimmed(evt.EventId),
            TotalTokens = evt.TotalTokens, ContextKind = Trimmed(evt.ContextKind),
            Kind = string.IsNullOrWhiteSpace(evt.Kind) ? "turn" : evt.Kind.Trim(),
            InputTokens = evt.InputTokens,
            OutputTokens = evt.OutputTokens,
            CacheReadTokens = evt.CacheReadTokens,
            CacheWriteTokens = evt.CacheWriteTokens,
            ContextUsedTokens = evt.ContextUsedTokens,
            ContextWindowTokens = evt.ContextWindowTokens,
            ContextPercent = evt.ContextUsedTokens is not null && evt.ContextWindowTokens is > 0
                ? Math.Round((decimal)evt.ContextUsedTokens.Value * 100m / evt.ContextWindowTokens.Value, 2)
                : evt.ContextPercent,
            CostUsd = evt.CostUsd,
            Purpose = Trimmed(evt.Purpose),
            RecordedAt = evt.Ts == default ? DateTime.UtcNow : evt.Ts
        };

        await using var conn = await _factory.OpenAsync(ct);
        var session = await _sessions.GetByInternalIdAsync(conn, usage.InternalSessionId, ct);
        if (session is null) return;
        await using (var tx = (DbTransaction)await conn.BeginTransactionAsync(ct))
        {
            await _aux.InsertUsageAsync(conn, tx, usage, ct);
            if (usage.IsReplay) { await tx.CommitAsync(ct); return; }
            await AppendLedgerAsync(conn, tx, session, "usage", $"usage:{usage.UsageId}", usage,
                usage.RecordedAt, ct);
            await tx.CommitAsync(ct);
        }
        _outputSignal.Pulse(session.InternalSessionId);
        await NotifyUsageObserversAsync(session, usage, ct);
    }

    /// <summary>Actualiza la operacion de compactacion que el runtime acaba de ejecutar.</summary>
    public async Task PublishSessionCompactionAsync(SessionCompactionEvent evt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(evt.InternalSessionId) || string.IsNullOrWhiteSpace(evt.OperationId)) return;
        await using var conn = await _factory.OpenAsync(ct);
        var session = await _sessions.GetByInternalIdAsync(conn, evt.InternalSessionId.Trim(), ct);
        if (session is null) return;
        var operation = new SessionCompactionData
        {
            OperationId = evt.OperationId.Trim(),
            InternalSessionId = session.InternalSessionId,
            Status = string.IsNullOrWhiteSpace(evt.Status) ? "completed" : evt.Status.Trim().ToLowerInvariant(),
            Reason = Trimmed(evt.Reason),
            CompletedAt = string.Equals(evt.Status, "started", StringComparison.OrdinalIgnoreCase)
                ? null
                : evt.Ts == default ? DateTime.UtcNow : evt.Ts
        };
        await using (var tx = (DbTransaction)await conn.BeginTransactionAsync(ct))
        {
            await _aux.UpdateCompactionAsync(conn, tx, operation, ct);
            await AppendLedgerAsync(conn, tx, session, "compaction",
                $"compaction:{operation.OperationId}:{operation.Status}", operation,
                operation.CompletedAt ?? DateTime.UtcNow, ct);
            await tx.CommitAsync(ct);
        }
        _outputSignal.Pulse(session.InternalSessionId);
        await NotifyCompactionObserversAsync(session, operation, ct);
    }

    // Uso y compactacion comparten el ledger de salida: Seq queda totalmente ordenado con los chunks
    // de chat y afterSeq sirve igual para output, usage y compaction. El Stream los proyecta como SSE
    // tipado y nunca como burbujas de agente.
    private Task AppendLedgerAsync(DbConnection conn, DbTransaction tx, AgentSessionData session,
        string stream, string sourceEventId, object payload, DateTime ts, CancellationToken ct)
        => _sessions.AppendOutputAsync(conn, tx, session.InternalSessionId, sourceEventId,
            stream, JsonSerializer.Serialize(payload), ts, ct, messageId: sourceEventId,
            phase: "final", title: stream, detail: null);

    // Poda primaria por mensajes logicos; tope duro opcional por filas.
    private async Task PruneIfNeededAsync(DbConnection conn, DbTransaction tx, string internalId, CancellationToken ct)
    {
        if (_options.MaxOutputMessagesPerSession > 0)
            await _sessions.PruneOutputAsync(conn, tx, internalId, _options.MaxOutputMessagesPerSession, ct);
        if (_options.MaxOutputLinesPerSession > 0)
            await _sessions.PruneOutputRowsAsync(conn, tx, internalId, _options.MaxOutputLinesPerSession, ct);
    }
}
