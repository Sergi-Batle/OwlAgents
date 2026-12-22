using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Agents;

// Server-Sent Events de las sesiones del propietario: cada cambio de estado (alta, arranque, turno,
// fin) en cuanto se persiste. Es lo que deja a OwlDesktop y OwlMobile encender el spinner de la lista
// sin sondear.
//
// Eventos:
//   ready   al conectar. El cliente relee la lista: lo ocurrido mientras estaba desconectado no se
//           reenvia.
//   session la fila resumida (mismo JSON que sessions/search; prompt recortado, sin Metadata).
//   resync  cambio masivo o cola desbordada: releer la lista entera.
//
// A diferencia de /sessions/{id}/stream no sondea SQL: lee el bus en memoria que alimenta el Business.
internal static class AgentSessionEventsStream
{
    private static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(15);

    // Mismo formato que las respuestas REST (camelCase, enums numericos): el cliente reutiliza su DTO.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task WriteAsync(HttpContext http, IAgentSessionChangeFeed feed,
        IAgentCallerContext caller, IHostApplicationLifetime lifetime, CancellationToken requestAborted)
    {
        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Response.Headers.ContentEncoding = "identity";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        // Un redeploy no debe esperar al timeout de apagado de Kestrel por cada cliente conectado.
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(requestAborted,
            lifetime.ApplicationStopping);
        var ct = stopping.Token;

        // Suscribirse ANTES de "ready": un cambio entre ambos llega como evento y no se pierde.
        using var subscription = feed.Subscribe(caller.OwnerUserId);
        try
        {
            await WriteEventAsync(http, "ready", new { ts = DateTime.UtcNow }, ct);
            while (!ct.IsCancellationRequested)
            {
                bool available;
                using (var keepAlive = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    keepAlive.CancelAfter(KeepAliveEvery);
                    try
                    {
                        available = await subscription.Reader.WaitToReadAsync(keepAlive.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Comentario SSE: mantiene viva la conexion a traves de proxies.
                        await http.Response.WriteAsync(": keep-alive\n\n", ct);
                        await http.Response.Body.FlushAsync(ct);
                        continue;
                    }
                }
                if (!available) return;

                while (subscription.Reader.TryRead(out var change))
                {
                    if (change.IsResync) await WriteEventAsync(http, "resync", new { }, ct);
                    else await WriteEventAsync(http, "session", change.Session!, ct);
                }
                if (subscription.TakeOverflow())
                    await WriteEventAsync(http, "resync", new { }, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cliente desconectado o host apagandose: fin normal del stream.
        }
    }

    private static async Task WriteEventAsync(HttpContext http, string eventName, object payload,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, payload.GetType(), JsonOptions);
        await http.Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
