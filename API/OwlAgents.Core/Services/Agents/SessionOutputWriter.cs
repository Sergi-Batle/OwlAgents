using System.Text;
using Microsoft.Extensions.Logging;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.Agents;

// Escritor append-only de salida de sesion: coalesce de deltas en filas "part" y sellado
// "final"/"rewrite" sin borrar deltas previos. Una instancia por sesion activa.
//
// Invariante: una fila nunca reemplaza a otra. Texto logico = concat de Chunk por Seq.
// SourceEventId = {provider}:{session}:{messageId}:p{ordinal} | :final (replay idempotente).
public sealed class SessionOutputWriter : IAsyncDisposable
{
    private static readonly TimeSpan CoalesceWindow = TimeSpan.FromMilliseconds(60);
    private const int CoalesceChars = 256;
    // Ancho de owl.AgentSessionOutput.MessageId / SourceEventId. El MessageId lo fabrica el
    // proveedor (tool_use_id de claude, itemId de codex, toolCallId ACP de grok), asi que no esta
    // acotado por nosotros: se topa aqui igual que el SourceEventId.
    private const int IdMax = 200;

    private readonly string _internalSessionId;
    private readonly string _provider;
    private readonly Func<SessionOutputEvent, CancellationToken, Task> _publish;
    private readonly ILogger? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, MessageBuffer> _messages = new(StringComparer.Ordinal);
    private string? _externalSessionId;
    private string _sessionKey;
    private CancellationTokenSource? _flushCts;
    private Task? _flushTask;
    // Ordered publication with bounded memory; SQL assigns Seq in this same order.
    private readonly OrderedEventQueue<SessionOutputEvent> _publications;
    private int _publishFailures;
    private bool _disposed;

    public SessionOutputWriter(
        string internalSessionId,
        string? externalSessionId,
        string provider,
        Func<SessionOutputEvent, CancellationToken, Task> publish,
        ILogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        _internalSessionId = internalSessionId ?? throw new ArgumentNullException(nameof(internalSessionId));
        _externalSessionId = string.IsNullOrWhiteSpace(externalSessionId) ? null : externalSessionId.Trim();
        _provider = string.IsNullOrWhiteSpace(provider) ? "agent" : provider.Trim();
        _sessionKey = _externalSessionId ?? _internalSessionId;
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _publications = new(PublishAsync, evt => 512L + 2L *
            ((evt.Chunk?.Length ?? 0) + (evt.Detail?.Length ?? 0) + (evt.Title?.Length ?? 0) +
             (evt.SourceEventId?.Length ?? 0) + (evt.MessageId?.Length ?? 0) +
             (evt.InternalSessionId?.Length ?? 0) + (evt.ExternalSessionId?.Length ?? 0) + (evt.Stream?.Length ?? 0)),
            ex => _logger?.LogError(ex, "Output publication queue failed session={Session}.", _internalSessionId));
    }

    // Actualiza el id externo cuando SessionStarted lo resuelve (codex thread / claude session...).
    // Solo afecta SourceEventId y ExternalSessionId de filas futuras.
    public void SetExternalSessionId(string? externalSessionId)
    {
        lock (_gate)
        {
            _externalSessionId = string.IsNullOrWhiteSpace(externalSessionId) ? null : externalSessionId.Trim();
            _sessionKey = _externalSessionId ?? _internalSessionId;
        }
    }

    // Acumula texto de un stream (agent/reasoning/...). Coalesce ~60ms o ~256 chars.
    // Conserva whitespace final hasta que llegue no-whitespace (sellado TrimEnd no fuerza rewrite).
    public void AppendDelta(string messageId, string stream, string text)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(messageId)) return;
        messageId = CapId(messageId, "msg");
        lock (_gate)
        {
            if (_disposed) return;
            var buf = GetOrCreate(messageId, stream);
            if (buf.Sealed) return;
            buf.Stream = string.IsNullOrWhiteSpace(stream) ? buf.Stream : stream.Trim();
            buf.PendingChunk.Append(text);
            buf.Accumulated.Append(text);
            ScheduleOrFlushLocked(messageId, buf, force: buf.PendingChunk.Length >= CoalesceChars);
        }
    }

    // Coalesce sobre el campo Detail de filas part (p.ej. salida de commandExecution).
    public void AppendDetail(string messageId, string text)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(messageId)) return;
        messageId = CapId(messageId, "msg");
        lock (_gate)
        {
            if (_disposed) return;
            var buf = GetOrCreate(messageId, "tool");
            if (buf.Sealed) return;
            buf.PendingDetail.Append(text);
            ScheduleOrFlushLocked(messageId, buf, force: buf.PendingDetail.Length >= CoalesceChars);
        }
    }

    // Publica una fila de herramienta (part o final) de una vez.
    public async Task PublishTool(string messageId, string stream, string? title, string? detail, string phase = "part")
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        messageId = CapId(messageId, "msg");
        var normalizedPhase = string.IsNullOrWhiteSpace(phase) ? "part" : phase.Trim();
        var isTerminal = string.Equals(normalizedPhase, "final", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(normalizedPhase, "rewrite", StringComparison.OrdinalIgnoreCase);
        var resolvedStream = string.IsNullOrWhiteSpace(stream) ? "tool" : stream.Trim();
        long rowSequence;

        lock (_gate)
        {
            if (_disposed) return;
            var buf = GetOrCreate(messageId, resolvedStream);
            if (buf.Sealed) return;
            if (title is not null) buf.Title = title;

            if (buf.PendingDetail.Length > 0 || buf.PendingChunk.Length > 0)
            {
                // Salida en vivo pendiente: sale antes que la fila de cierre para no perder orden.
                var pendingDetail = buf.PendingDetail.Length > 0 ? buf.PendingDetail.ToString() : null;
                var pendingChunk = buf.PendingChunk.ToString();
                buf.ClearPending();
                EnqueueLocked(NextPartId(buf, messageId), resolvedStream, pendingChunk,
                    messageId, "part", title, pendingDetail);
            }

            var sourceEventId = isTerminal ? FinalId(messageId) : NextPartId(buf, messageId);
            if (isTerminal) buf.Release();
            rowSequence = EnqueueLocked(sourceEventId, resolvedStream, "", messageId, normalizedPhase, title, detail);
        }

        await _publications.WaitAsync(rowSequence).ConfigureAwait(false);
    }

    // Sella el mensaje: flush de pendientes + fila final (sufijo) o rewrite si el canonico diverge.
    public async Task Seal(string messageId, string stream, string? canonico = null, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return;
        messageId = CapId(messageId, "msg");

        long finalSequence;

        lock (_gate)
        {
            if (_disposed) return;
            var buf = GetOrCreate(messageId, stream);
            if (buf.Sealed) return;

            var resolvedStream = string.IsNullOrWhiteSpace(stream) ? buf.Stream : stream.Trim();
            var resolvedTitle = title ?? buf.Title;

            if (buf.PendingChunk.Length > 0 || buf.PendingDetail.Length > 0)
            {
                var pendingChunk = buf.PendingChunk.ToString();
                var pendingDetail = buf.PendingDetail.Length > 0 ? buf.PendingDetail.ToString() : null;
                buf.ClearPending();
                EnqueueLocked(NextPartId(buf, messageId), resolvedStream, pendingChunk,
                    messageId, "part", resolvedTitle, pendingDetail);
            }

            string phase;
            string chunk;
            if (canonico is null)
            {
                // Sin canonico: solo cerramos con sufijo vacio (los parts ya llevan el texto).
                phase = "final";
                chunk = "";
            }
            else if (buf.Accumulated.MatchesPrefix(canonico, out var matchedLen))
            {
                phase = "final";
                chunk = matchedLen >= canonico.Length ? "" : canonico[matchedLen..];
            }
            else
            {
                phase = "rewrite";
                chunk = canonico;
                _logger?.LogWarning(
                    "SessionOutputWriter rewrite sesion={Session} message={Message}: acumulado diverge del canonico (accLen={Acc} canLen={Can}).",
                    _internalSessionId, messageId, buf.Accumulated.Length, canonico.Length);
            }

            buf.Release();
            // The timer covers every message. Other streams may still have a small delta pending.
            finalSequence = EnqueueLocked(FinalId(messageId), resolvedStream, chunk, messageId, phase, resolvedTitle, null);
        }

        await _publications.WaitAsync(finalSequence).ConfigureAwait(false);
    }

    // Fuerza flush de todos los buffers pendientes (sin sellar).
    public Task FlushAsync()
    {
        lock (_gate)
        {
            FlushPendingLocked();
            return _publications.DrainAsync();
        }
    }

    private void FlushPendingLocked()
    {
        foreach (var (messageId, buf) in _messages)
        {
            if (buf.Sealed || (buf.PendingChunk.Length == 0 && buf.PendingDetail.Length == 0)) continue;
            EnqueueLocked(NextPartId(buf, messageId), buf.Stream, buf.PendingChunk.ToString(),
                messageId, "part", buf.Title, buf.PendingDetail.Length > 0 ? buf.PendingDetail.ToString() : null);
            buf.ClearPending();
        }
        CancelFlushTimerLocked();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            FlushPendingLocked();
        }
        await _publications.DisposeAsync().ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var buffer in _messages.Values) buffer.Accumulated.Dispose();
            _messages.Clear();
        }
    }

    public Task DrainAsync() => _publications.DrainAsync();

    internal long InMemoryPublicationBytes => _publications.InMemoryBytes;
    internal long PendingPublicationBytes => _publications.PendingBytes;

    // ---- internos ----

    private MessageBuffer GetOrCreate(string messageId, string stream)
    {
        if (!_messages.TryGetValue(messageId, out var buf))
        {
            buf = new MessageBuffer
            {
                Stream = string.IsNullOrWhiteSpace(stream) ? "agent" : stream.Trim()
            };
            _messages[messageId] = buf;
        }
        return buf;
    }

    private void ScheduleOrFlushLocked(string messageId, MessageBuffer buf, bool force)
    {
        if (force)
        {
            if (buf.PendingChunk.Length == 0 && buf.PendingDetail.Length == 0) return;
            var chunk = buf.PendingChunk.ToString();
            var detail = buf.PendingDetail.Length > 0 ? buf.PendingDetail.ToString() : null;
            buf.ClearPending();
            // Admission preserves order and never waits for the SQL consumer.
            EnqueueLocked(NextPartId(buf, messageId), buf.Stream, chunk, messageId, "part", buf.Title, detail);
            return;
        }

        if (_flushTask is { IsCompleted: false } && _flushCts is not null) return;
        _flushCts?.Cancel();
        _flushCts?.Dispose();
        _flushCts = new CancellationTokenSource();
        var token = _flushCts.Token;
        _flushTask = FlushAfterWindowAsync(token);
    }

    private async Task FlushAfterWindowAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(CoalesceWindow, _timeProvider, token).ConfigureAwait(false);
            lock (_gate) FlushPendingLocked();
        }
        catch (OperationCanceledException) { /* reprogramado o dispose */ }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "SessionOutputWriter flush fallido sesion={Session}.", _internalSessionId);
        }
    }

    private void CancelFlushTimerLocked()
    {
        try { _flushCts?.Cancel(); } catch { /* ignore */ }
        _flushCts?.Dispose();
        _flushCts = null;
    }

    // Encola una fila. Se llama SIEMPRE con _gate tomado: el orden de
    // encolado es el orden de INSERT (y por tanto de Seq), que es lo que sostiene el CONCAT.
    private long EnqueueLocked(string sourceEventId, string stream, string chunk, string messageId,
        string phase, string? title, string? detail)
    {
        var evt = new SessionOutputEvent
        {
            InternalSessionId = _internalSessionId,
            ExternalSessionId = _externalSessionId,
            Seq = 0,
            SourceEventId = sourceEventId,
            Stream = string.IsNullOrWhiteSpace(stream) ? "agent" : stream,
            Chunk = chunk,
            MessageId = messageId,
            Phase = phase,
            Title = title,
            Detail = detail,
            Ts = DateTime.UtcNow
        };
        return _publications.Enqueue(evt);
    }

    private string NextPartId(MessageBuffer buf, string messageId)
    {
        var ordinal = ++buf.PartOrdinal;
        return CapId($"{_provider}:{_sessionKey}:{messageId}:p{ordinal}", "event");
    }

    private string FinalId(string messageId)
        => CapId($"{_provider}:{_sessionKey}:{messageId}:final", "event");

    // Los ids largos degradan a hash estable: el replay sigue siendo idempotente (misma entrada,
    // mismo id) y las filas 'part' y 'final' de un mismo mensaje siguen agrupando igual.
    private static string CapId(string value, string prefix)
        => value.Length <= IdMax ? value : $"{prefix}:" + Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..40];

    private async Task PublishAsync(SessionOutputEvent evt)
    {
        try
        {
            await _publish(evt, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Perder una fila deja la sesion MUDA sin que nada falle: el proceso del agente sigue
            // vivo y trabajando, pero owl_agent_output / owl_agent_wait no ven nada y desde el
            // llamador es indistinguible de un agente colgado. Por eso es Error, no Warning, y
            // ademas se intenta dejar una marca visible en el propio transcript.
            var failures = Interlocked.Increment(ref _publishFailures);
            _logger?.LogError(ex,
                "SessionOutputWriter no pudo publicar sesion={Session} source={Source} message={Message} " +
                "phase={Phase} stream={Stream} fallos={Fallos}.",
                _internalSessionId, evt.SourceEventId, evt.MessageId, evt.Phase, evt.Stream, failures);
            if (failures == 1) await PublishDegradedMarkerAsync(ex).ConfigureAwait(false);
        }
    }

    // Marca unica por sesion en el stream por defecto ('agent'), que es el que lee owl_agent_output
    // sin argumentos. SourceEventId determinista: el dedup evita repetirla aunque se reintente.
    // Sin MessageId ni Detail y con texto corto para que no pueda fallar por las mismas causas.
    private async Task PublishDegradedMarkerAsync(Exception cause)
    {
        string? externalSessionId;
        lock (_gate) externalSessionId = _externalSessionId;
        var reason = cause.Message.ReplaceLineEndings(" ").Trim();
        if (reason.Length > 300) reason = reason[..300] + "…";
        try
        {
            await _publish(new SessionOutputEvent
            {
                InternalSessionId = _internalSessionId,
                ExternalSessionId = externalSessionId,
                Seq = 0,
                SourceEventId = $"owl:output-degraded:{_provider}",
                Stream = "agent",
                Chunk = $"[owl] La salida de esta sesion esta incompleta: no se pudo persistir al menos una " +
                        $"fila ({reason}). El agente sigue vivo; detalles en owlagents-api.log.",
                Phase = "final",
                Ts = DateTime.UtcNow
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "SessionOutputWriter tampoco pudo publicar la marca de salida degradada " +
                "sesion={Session}.", _internalSessionId);
        }
    }

    private sealed class MessageBuffer
    {
        public string Stream { get; set; } = "agent";
        public MessageTextFingerprint Accumulated { get; } = new();
        public StringBuilder PendingChunk { get; private set; } = new();
        public StringBuilder PendingDetail { get; private set; } = new();
        public int PartOrdinal;
        public bool Sealed;
        public string? Title { get; set; }

        public void ClearPending()
        {
            if (PendingChunk.Capacity > 4096) PendingChunk = new(); else PendingChunk.Clear();
            if (PendingDetail.Capacity > 4096) PendingDetail = new(); else PendingDetail.Clear();
        }

        public void Release()
        {
            Sealed = true;
            Accumulated.Dispose();
            PendingChunk = new();
            PendingDetail = new();
            Title = null;
        }
    }
}
