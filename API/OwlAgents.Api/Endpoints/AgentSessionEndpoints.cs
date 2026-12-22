using Microsoft.AspNetCore.Mvc;
using OwlAgents.Api.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Endpoints;

// Superficie HTTP del motor de sesiones de agente. Se publica DOS VECES con los mismos handlers:
// /api/agents/... (rutas historicas, las que llaman OwlDesktop y OwlMobile) y /api/v1/agents/...
// (contrato versionado para consumidores nuevos). Autorizacion: politica AgentApi, que exige API key
// solo si Agents:RequireApiKey esta activo.
internal static class AgentSessionEndpoints
{
    public const string PolicyName = "AgentApi";

    public static void MapAgentSessionEndpoints(this WebApplication app)
    {
        // Hub saliente reservado para runtimes remotos. El runtime local ejecuta Codex app-server,
        // Claude Agent SDK/CLI headless, pi RPC y Grok ACP directamente dentro de OwlCore.
        if (!app.Configuration.GetValue<bool>("Agents:LocalOnly")) app.MapHub<AgentBridgeHub>("/hubs/agent-bridge");

        MapGroup(app.MapGroup("/api/agents").RequireAuthorization(PolicyName));
        MapGroup(app.MapGroup("/api/v1/agents").RequireAuthorization(PolicyName).WithTags("agents"));
    }

    private static void MapGroup(RouteGroupBuilder agents)
    {
        // Webhooks son recursos del propietario autenticado, no suscripciones globales. El secreto
        // solo viaja en create/rotate; los objetos del listado estan siempre redacted.
        agents.MapGet("/webhooks", async (AgentWebhookBusiness business, CancellationToken ct)
            => Results.Ok(await business.ListAsync(ct)));
        agents.MapPost("/webhooks", async ([FromBody] CreateAgentWebhookRq rq,
            AgentWebhookBusiness business, IWebHostEnvironment environment, CancellationToken ct)
            => Results.Ok(await business.CreateAsync(rq, environment.IsDevelopment(), ct)));
        agents.MapPut("/webhooks/{webhookId}", async (string webhookId, [FromBody] UpdateAgentWebhookRq rq,
            AgentWebhookBusiness business, IWebHostEnvironment environment, CancellationToken ct)
            => Results.Ok(await business.UpdateAsync(webhookId, rq, environment.IsDevelopment(), ct)));
        agents.MapDelete("/webhooks/{webhookId}", async (string webhookId,
            AgentWebhookBusiness business, CancellationToken ct) =>
        {
            await business.DeleteAsync(webhookId, ct);
            return Results.NoContent();
        });

        agents.MapPost("/sessions/start", async ([FromBody] StartSessionRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.StartSessionAsync(rq, ct)));

        // /sessions/start-ticket vive en TicketEndpoints: es dominio Ticket, no motor.

        agents.MapPost("/sessions/search", async ([FromBody] GetSessionsRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetSessionsAsync(rq, ct)));

        agents.MapPost("/sessions/output", async ([FromBody] GetSessionOutputRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetSessionOutputAsync(rq, ct)));

        agents.MapPost("/sessions/questions", async ([FromBody] ListAgentQuestionsRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.ListQuestionsAsync(rq, ct)));
        agents.MapPost("/sessions/questions/answer", async ([FromBody] AnswerAgentQuestionRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.AnswerQuestionAsync(rq, ct)));
        agents.MapPost("/sessions/questions/cancel", async ([FromBody] CancelAgentQuestionRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.CancelQuestionAsync(rq, ct)));

        // Esperas durables (mig. 117): observacion persistida de uno o varios turnos, recuperable por
        // waitId + cursor de eventos tras perder una respuesta HTTP. Cancelar solo deja de observar.
        agents.MapPost("/waits/register", async ([FromBody] RegisterAgentWaitRq rq,
            AgentWaitBusiness business, CancellationToken ct)
            => Results.Ok(await business.RegisterAsync(rq, ct)));
        agents.MapPost("/waits/result", async ([FromBody] GetAgentWaitResultRq rq,
            AgentWaitBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetResultAsync(rq, ct)));
        agents.MapPost("/waits/cancel", async ([FromBody] CancelAgentWaitRq rq,
            AgentWaitBusiness business, CancellationToken ct)
            => Results.Ok(await business.CancelAsync(rq, ct)));

        // Grupos de agentes y jerarquia (mig. 118). Todo es del propietario autenticado: un grupo ajeno
        // es 404. Crear con un nombre existente lo reutiliza (Created=false).
        agents.MapPost("/groups", async ([FromBody] CreateAgentsGroupRq rq,
            AgentsGroupBusiness business, CancellationToken ct)
            => Results.Ok(await business.CreateAsync(rq, ct)));
        agents.MapPost("/groups/search", async ([FromBody] GetAgentsGroupsRq rq,
            AgentsGroupBusiness business, CancellationToken ct)
            => Results.Ok(await business.ListAsync(rq, ct)));
        agents.MapGet("/groups/{agentsGroupId:int}", async (int agentsGroupId,
            AgentsGroupBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetAsync(agentsGroupId, ct)));
        agents.MapPut("/groups/{agentsGroupId:int}", async (int agentsGroupId, [FromBody] UpdateAgentsGroupRq rq,
            AgentsGroupBusiness business, CancellationToken ct) =>
        {
            rq.AgentsGroupID = agentsGroupId;
            return Results.Ok(await business.UpdateAsync(rq, ct));
        });
        agents.MapDelete("/groups/{agentsGroupId:int}", async (int agentsGroupId,
            AgentsGroupBusiness business, CancellationToken ct) =>
        {
            await business.DeleteAsync(new DeleteAgentsGroupRq { AgentsGroupID = agentsGroupId }, ct);
            return Results.NoContent();
        });
        // Self, padre, hijos, hermanos, roster en arbol, roles y capacidades. Nunca devuelve credenciales.
        agents.MapPost("/groups/context", async ([FromBody] GetAgentGroupContextRq rq,
            AgentsGroupBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetContextAsync(rq, ct)));
        agents.MapPost("/sessions/membership", async ([FromBody] UpdateSessionMembershipRq rq,
            AgentsGroupBusiness business, CancellationToken ct)
            => Results.Ok(await business.UpdateMembershipAsync(rq, ct)));
        // Mensaje identificado entre sesiones del mismo grupo (credencial de sesion obligatoria). El
        // envio anonimo del propietario sigue siendo /sessions/send, sin cambios.
        agents.MapPost("/sessions/agent-message", async ([FromBody] SendAgentMessageRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.SendAgentMessageAsync(rq, ct)));

        agents.MapGet("/sessions/{internalSessionId}/usage", async (string internalSessionId, long? afterId,
            int? limit, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetSessionUsageAsync(internalSessionId, afterId ?? 0, limit ?? 100, ct)));

        agents.MapGet("/providers/limits", async (string? provider, string? machineId,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetProviderLimitsAsync(provider, machineId, ct)));
        agents.MapPost("/capacity", async ([FromBody] GetSessionsRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetCapacityAsync(rq, ct)));

        agents.MapGet("/sessions/{internalSessionId}/attachments/{attachmentId}", async (string internalSessionId,
            string attachmentId, AgentSessionBusiness business, CancellationToken ct) =>
        {
            var attachment = await business.GetAttachmentAsync(internalSessionId, attachmentId, ct);
            return Results.File(attachment.Content, attachment.Data.MimeType, attachment.Data.Name);
        });

        agents.MapPost("/sessions/file-changes", async ([FromBody] GetSessionFileChangesRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetSessionFileChangesAsync(rq, ct)));

        agents.MapPost("/sessions/todos", async ([FromBody] GetSessionTodosRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetSessionTodosAsync(rq, ct)));

        agents.MapPost("/sessions/send", async ([FromBody] SendSessionMessageRq rq,
            AgentSessionBusiness business, CancellationToken ct) =>
        {
            await business.SendMessageAsync(rq, ct);
            return Results.NoContent();
        });

        // Modelo/thinking de una sesion ya arrancada (proveedor fijo; aplica al siguiente turno).
        agents.MapPost("/sessions/model", async ([FromBody] UpdateSessionModelRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.UpdateSessionModelAsync(rq, ct)));

        agents.MapPost("/sessions/stop", async ([FromBody] StopSessionRq rq,
            AgentSessionBusiness business, CancellationToken ct) =>
        {
            await business.StopSessionAsync(rq, ct);
            return Results.NoContent();
        });

        agents.MapPost("/sessions/{internalSessionId}/compact", async (string internalSessionId,
            [FromBody] CompactSessionRq? rq, AgentSessionBusiness business, CancellationToken ct) =>
        {
            rq ??= new CompactSessionRq();
            rq.InternalSessionId = internalSessionId;
            try
            {
                return Results.Accepted($"sessions/{internalSessionId}/compact",
                    await business.CompactSessionAsync(rq, ct));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Idle", StringComparison.OrdinalIgnoreCase) ||
                                                       ex.Message.Contains("compactacion", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Conflict(new { code = "COMPACTION_CONFLICT", detail = ex.Message });
            }
        });

        // Salida en vivo por SSE. Alternativa al polling de /sessions/output para clientes que
        // prefieren empuje; comparte cursor (AfterSeq) para poder reanudar sin huecos.
        agents.MapGet("/sessions/{internalSessionId}/stream", (string internalSessionId, long? afterSeq,
            HttpContext http, AgentSessionBusiness business, CancellationToken ct)
            => AgentSessionStream.WriteAsync(http, business, internalSessionId, afterSeq ?? 0, ct));

        // Cambios de estado de todas las sesiones del propietario por SSE (alta, arranque, fin).
        // Las listas de los clientes encienden el spinner en cuanto una sesion arranca.
        agents.MapGet("/sessions/events", (HttpContext http, IAgentSessionChangeFeed feed,
            IAgentCallerContext caller, IHostApplicationLifetime lifetime, CancellationToken ct)
            => AgentSessionEventsStream.WriteAsync(http, feed, caller, lifetime, ct));

        // Sesiones nativas del host que OwlCore aun no gobierna (equivalente agnostico de
        // /api/codex/sessions/recent).
        agents.MapGet("/sessions/native", async (string? provider, int? limit,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetNativeSessionsAsync(provider, limit ?? 10, ct)));

        // Adopta una sesion nativa como owl.AgentSession (equivalente agnostico de
        // /api/codex/sessions/{threadId}/load): a partir de ahi se gobierna con la API generica.
        agents.MapPost("/sessions/import", async ([FromBody] ImportAgentSessionRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.ImportSessionAsync(rq, ct)));

        // Catalogo de workspaces donde se puede arrancar (owl.AgentWorkspace). Con
        // Agents:AllowRawPaths=false es la UNICA forma de decirle a la API donde ejecutar.
        agents.MapGet("/workspaces", async (bool? includeDisabled, AgentSessionBusiness business,
            CancellationToken ct)
            => Results.Ok(await business.GetWorkspacesAsync(includeDisabled ?? false, ct)));
        agents.MapGet("/mcps", async (AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetMcpsAsync(ct)));
        agents.MapPost("/workspaces", async ([FromBody] CreateAgentWorkspaceRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.CreateWorkspaceAsync(rq, ct)));
        agents.MapPut("/workspaces/{workspaceId}", async (string workspaceId,
            [FromBody] UpdateAgentWorkspaceRq rq, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.UpdateWorkspaceAsync(workspaceId, rq, ct)));
        agents.MapDelete("/workspaces/{workspaceId}", async (string workspaceId,
            AgentSessionBusiness business, CancellationToken ct) =>
        {
            await business.DeleteWorkspaceAsync(workspaceId, ct);
            return Results.NoContent();
        });

        // Capacidades declaradas por proveedor: el cliente deja de llevar reglas propias cableadas.
        agents.MapGet("/providers/capabilities", (IAgentProviderRegistry registry)
            => Results.Ok(BuildCapabilities(registry)));

        agents.MapGet("/machines", async (AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetMachinesAsync(ct)));

        // Alta de un consumidor de la API (requiere Agents:AdminToken). Devuelve la API key una sola vez.
        agents.MapPost("/clients", async ([FromBody] RegisterAgentApiClientRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.RegisterApiClientAsync(rq, ct)));

        // Aprovisiona una maquina (requiere Agents:AdminToken). Devuelve el MachineToken una sola vez.
        agents.MapPost("/machines", async ([FromBody] RegisterMachineRq rq,
            AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.RegisterMachineAsync(rq, ct)));
    }

    private static GetAgentProviderCapabilitiesRs BuildCapabilities(IAgentProviderRegistry registry)
        => new()
        {
            Providers = registry.Providers.Select(provider => new AgentProviderCapabilitiesData
            {
                ProviderKey = provider.Key,
                Aliases = [.. provider.Aliases],
                SupportsResume = provider.Capabilities.SupportsResume,
                SupportsSteering = provider.Capabilities.SupportsSteering,
                SupportsFileChanges = provider.Capabilities.SupportsFileChanges,
                SupportsUsageReporting = provider.Capabilities.SupportsUsageReporting,
                SupportsImages = provider.Capabilities.SupportsImages,
                SupportsFollowUp = provider.Capabilities.SupportsFollowUp,
                SupportsManualCompaction = provider.Capabilities.SupportsManualCompaction,
                SupportsSessionListing = provider.Capabilities.SupportsSessionListing,
                ThinkingLevels = [.. provider.Capabilities.ThinkingLevels],
                ThinkingNote = provider.Capabilities.ThinkingNote
            }).ToList()
        };
}
