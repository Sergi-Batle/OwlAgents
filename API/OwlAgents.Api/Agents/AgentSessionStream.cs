using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Agents;

// Server-Sent Events de una sesion: mismas filas que devuelve /sessions/output, pero empujadas segun
// aparecen. El cursor es el mismo (Seq), asi que un cliente puede alternar polling y stream sin huecos
// ni duplicados.
//
// Commit signals wake the reader; a recovery poll covers missed signals and other API instances.
internal static class AgentSessionStream
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ActiveCoalesce = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(15);
    // Margen tras el estado terminal para no cortar mientras aun se estan escribiendo las ultimas filas.
    private static readonly TimeSpan TerminalGrace = TimeSpan.FromSeconds(2);

    public static Task WriteAsync(HttpContext http, AgentSessionBusiness business,
        string internalSessionId, long afterSeq, CancellationToken ct)
        => WriteAsync(http, business.GetSessionStreamOutputAsync,
            business.SubscribeToOutput(internalSessionId), internalSessionId, afterSeq, ct);

    internal static async Task WriteAsync(HttpContext http,
        Func<GetSessionOutputRq, CancellationToken, Task<GetSessionOutputRs>> read,
        AgentOutputSignal.Subscription subscription, string internalSessionId, long afterSeq, CancellationToken ct)
    {
        using var watch = subscription;
        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        // Defensa contra cualquier capa que comprima o bufferice por su cuenta (response compression
        // con un MimeTypes ampliado, IIS/ANCM): un stream agrupado no llega hasta que se cierra.
        http.Response.Headers.ContentEncoding = "identity";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var cursor = afterSeq;
        var lastWrite = DateTime.UtcNow;
        DateTime? terminalSince = null;
        (SessionStatus Status, string? Reason, long Seq)? lastStatus = null;

        while (!ct.IsCancellationRequested)
        {
            var readAt = DateTime.UtcNow;
            var frame = new StringBuilder();
            var page = await read(new GetSessionOutputRq
            {
                InternalSessionId = internalSessionId,
                AfterSeq = cursor,
                MaxLines = 200
            }, ct);

            // Sesion inexistente o de otro propietario: se cierra el stream igual que responde el poll.
            if (page.Session is null)
            {
                AppendEvent(frame, "session-missing", new { internalSessionId });
                await WriteFrameAsync(http, frame, ct);
                return;
            }

            foreach (var row in page.Output)
            {
                // Las filas estructurales ocupan un Seq del mismo ledger, pero no son output de chat.
                // Asi un reconnect con afterSeq no puede observar huecos entre texto, usage y compact.
                if (string.Equals(row.Stream, "usage", StringComparison.OrdinalIgnoreCase))
                {
                    AppendStructuredEvent(frame, "usage", row);
                }
                else if (string.Equals(row.Stream, "compaction", StringComparison.OrdinalIgnoreCase))
                {
                    AppendStructuredEvent(frame, "compaction", row);
                }
                else
                {
                    AppendEvent(frame, "output", row);
                }
                lastWrite = DateTime.UtcNow;
            }
            cursor = page.LastSeq;

            var status = (page.Session.Status, page.Session.StatusReason, cursor);
            var wroteStatus = lastStatus != status;
            if (wroteStatus)
                AppendEvent(frame, "status", new
                {
                    page.Session.InternalSessionId,
                    Status = page.Session.Status.ToString(),
                    page.Session.StatusReason,
                    LastSeq = cursor
                });
            lastStatus = status;

            if (page.Output.Count > 0 || wroteStatus)
            {
                await WriteFrameAsync(http, frame, ct);
                lastWrite = DateTime.UtcNow;
            }

            var terminal = page.Session.Status is SessionStatus.Completed or SessionStatus.Stopped
                or SessionStatus.Failed;
            if (terminal)
            {
                terminalSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - terminalSince > TerminalGrace && page.Output.Count == 0) return;
            }
            else
            {
                terminalSince = null;
            }

            // Comentario SSE: mantiene viva la conexion a traves de proxies sin ensuciar el flujo.
            if (DateTime.UtcNow - lastWrite > KeepAliveEvery)
            {
                await WriteFrameAsync(http, new StringBuilder(": keep-alive\n\n"), ct);
                lastWrite = DateTime.UtcNow;
            }

            // Do not rate-limit historical pages when reconnecting from an old cursor.
            if (page.Output.Count >= 200 || (page.Output.Count > 0 && cursor < page.Session.LastSeq))
                continue;
            try
            {
                await watch.WaitAsync(terminal ? TerminalGrace : PollInterval, ct);
                // A stream of commit signals must not cause one SQL read per published token.
                var remaining = ActiveCoalesce - (DateTime.UtcNow - readAt);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private static void AppendEvent(StringBuilder frame, string eventName, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        frame.Append("event: ").Append(eventName).Append("\ndata: ").Append(json).Append("\n\n");
    }

    private static async Task WriteFrameAsync(HttpContext http, StringBuilder frame, CancellationToken ct)
    {
        await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(frame.ToString()), ct);
        await http.Response.Body.FlushAsync(ct);
    }

    private static void AppendStructuredEvent(StringBuilder frame, string eventName,
        OwlAgents.BaseTypes.Entities.Agents.SessionOutputData row)
    {
        // El wrapper aporta Seq al consumidor sin contaminar los DTOs de usage/compaction del REST.
        // Payload corrupto nunca derriba el stream: aun se entrega el texto crudo con su cursor.
        object value;
        try { value = JsonSerializer.Deserialize<JsonElement>(row.Chunk); }
        catch (JsonException) { value = row.Chunk; }
        AppendEvent(frame, eventName, new { row.Seq, row.Ts, data = value });
    }
}
