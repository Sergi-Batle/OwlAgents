using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Services.Webhooks;

// Entrega los cambios de estado de sesion a las suscripciones de owl.AgentWebhook (mig. 028). Es el
// sustituto generico del push FCM: cualquier integracion recibe el evento por HTTP, firmado con
// HMAC-SHA256 del cuerpo en la cabecera X-Owl-Signature.
//
// Un webhook lento o caido NO puede frenar la sesion: el envio tiene timeout corto y el fallo se
// registra en la fila (LastStatus/LastError) sin propagarse.
public sealed class WebhookSessionStatusObserver : IAgentSessionObserver
{
    public const string EventName = "session.status";
    public const string UsageEventName = "session.usage";
    public const string CompactionEventName = "session.compaction";
    public const string SignatureHeader = "X-Owl-Signature";
    public const string HttpClientName = "owl-webhooks";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly IAgentDbConnectionFactory _factory;
    private readonly AgentWebhookDatabase _webhooks;
    private readonly IHttpClientFactory _http;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<WebhookSessionStatusObserver> _logger;

    public WebhookSessionStatusObserver(IAgentDbConnectionFactory factory, AgentWebhookDatabase webhooks,
        IHttpClientFactory http, IHostEnvironment environment,
        ILogger<WebhookSessionStatusObserver> logger)
    {
        _factory = factory;
        _webhooks = webhooks;
        _http = http;
        _environment = environment;
        _logger = logger;
    }

    public Task OnStatusChangedAsync(AgentSessionData session, SessionStatus previous, string? reason,
        CancellationToken ct = default)
    {
        var payload = new
        {
            @event = EventName,
            sessionId = session.InternalSessionId,
            externalSessionId = session.ExternalSessionId,
            provider = session.Provider,
            status = session.Status.ToString(),
            previousStatus = previous.ToString(),
            reason,
            machineId = session.MachineId,
            workspaceId = session.WorkspaceId,
            externalRefType = session.ExternalRefType,
            externalRefId = session.ExternalRefId,
            title = session.Title,
            ts = DateTime.UtcNow
        };
        return PublishNonBlockingAsync(session, EventName, payload);
    }

    public Task OnUsageChangedAsync(AgentSessionData session, SessionUsageData usage, CancellationToken ct = default)
        => PublishNonBlockingAsync(session, UsageEventName, new { @event = UsageEventName, sessionId = session.InternalSessionId,
            provider = session.Provider, usage, ts = DateTime.UtcNow }, ct);

    public Task OnCompactionAsync(AgentSessionData session, SessionCompactionData compaction, CancellationToken ct = default)
        => PublishNonBlockingAsync(session, CompactionEventName, new { @event = CompactionEventName, sessionId = session.InternalSessionId,
            provider = session.Provider, compaction, ts = DateTime.UtcNow }, ct);

    // El observer no forma parte del camino critico del runtime: timeout/caida del destino nunca retrasa
    // una transicion, snapshot o compactacion. No hay outbox ni reintentos durables en esta entrega.
    private Task PublishNonBlockingAsync(AgentSessionData session, string eventName, object payload,
        CancellationToken ignored = default)
    {
        _ = Task.Run(async () =>
        {
            try { await PublishAsync(session, eventName, payload, CancellationToken.None); }
            catch (Exception ex) { _logger.LogWarning(ex, "Webhook publish fallo para {Session}.", session.InternalSessionId); }
        });
        return Task.CompletedTask;
    }

    private async Task PublishAsync(AgentSessionData session, string eventName, object payload, CancellationToken ct)
    {
        await using var conn = await _factory.OpenAsync(ct);
        var subscriptions = await _webhooks.ListForOwnerAsync(conn, session.OwnerUserId, ct);
        if (subscriptions.Count == 0) return;
        var body = JsonSerializer.Serialize(payload);
        foreach (var webhook in subscriptions)
        {
            if (!Subscribes(webhook, eventName)) continue;
            var (status, error) = await DeliverAsync(webhook, body, ct);
            await _webhooks.RecordAttemptAsync(conn, webhook.WebhookId, status, error, DateTime.UtcNow, ct);
        }
    }

    private async Task<(int? Status, string? Error)> DeliverAsync(AgentWebhookData webhook, string body,
        CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);

            var destination = new Uri(webhook.Url, UriKind.Absolute);
            await AgentWebhookBusiness.ValidateDestinationAsync(destination,
                _environment.IsDevelopment(), cts.Token);

            var client = _http.CreateClient(HttpClientName);
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            content.Headers.Add(SignatureHeader, "sha256=" + Sign(webhook.Secret, body));

            using var response = await client.PostAsync(webhook.Url, content, cts.Token);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("Webhook {Webhook} devolvio {Status}.", webhook.WebhookId,
                    (int)response.StatusCode);
            return ((int)response.StatusCode, response.IsSuccessStatusCode ? null : response.ReasonPhrase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Webhook {Webhook} fallo.", webhook.WebhookId);
            return (null, Truncate(ex.Message));
        }
    }

    public static string Sign(string secret, string body)
        => Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret ?? ""), Encoding.UTF8.GetBytes(body ?? "")));

    private static bool Subscribes(AgentWebhookData webhook, string eventName)
        => string.IsNullOrWhiteSpace(webhook.Events) ||
           webhook.Events.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
               .Contains(eventName, StringComparer.OrdinalIgnoreCase);

    private static string Truncate(string value)
        => value.Length <= 490 ? value : value[..490] + "...";
}
