using Microsoft.AspNetCore.Mvc;
using OwlAgents.Contracts.Lookups;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Business.Cache;

namespace OwlAgents.Api.Endpoints;

// Catalogo de proveedores, modelos y skills (owl.AgentProviderType / owl.LlmType / owl.Skill) y cache
// de arranque de la seccion de agentes. Antes vivian en /api/lookups/* y dentro de
// /api/cache/owl-desktop, en OwlCore.
internal static class AgentLookupEndpoints
{
    public static void MapAgentLookupEndpoints(this WebApplication app)
    {
        MapGroup(app.MapGroup("/api/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName));
        MapGroup(app.MapGroup("/api/v1/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName).WithTags("agents"));
    }

    private static void MapGroup(RouteGroupBuilder agents)
    {
        agents.MapPost("/providers", async ([FromBody] GetAgentProvidersRq rq, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetAgentProvidersAsync(rq, ct)));

        agents.MapPost("/llmtypes", async ([FromBody] GetLlmTypesRq rq, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetLlmTypesAsync(rq, ct)));

        // Un modelo por id: lo consume the issue tracker al arrancar una sesion desde un ticket.
        agents.MapGet("/llmtypes/{llmTypeId:int}", async (int llmTypeId, AgentSessionBusiness business, CancellationToken ct)
            => await business.GetLlmTypeAsync(llmTypeId, ct) is { } llm
                ? Results.Ok(llm)
                : Results.NotFound());

        // Alta/actualizacion del catalogo de modelos con lo que devuelven los CLI (el descubrimiento
        // corre en el cliente, que es quien tiene los CLI y sus credenciales).
        agents.MapPost("/llmtypes/sync", async ([FromBody] SyncLlmTypesRq rq, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.SyncLlmTypesAsync(rq, ct)));

        // Catalogo owl.TicketStatus en solo lectura (tabla de the issue tracker): lo consumen los presets de
        // sesion para atar una configuracion a una fase del ticket.
        agents.MapPost("/ticketstatuses", async ([FromBody] GetTicketStatusesRq rq, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetTicketStatusesAsync(rq, ct)));

        agents.MapPost("/skills", async ([FromBody] GetSkillsRq rq, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetSkillsAsync(rq, ct)));

        // Una skill con su markdown (owl.Skill.Value). Fuera del listado: ese alimenta la cache de
        // arranque del escritorio y no debe arrastrar el texto de todas las skills.
        agents.MapPost("/skill", async ([FromBody] GetSkillRq rq, AgentSessionBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetSkillAsync(rq, ct)));

        agents.MapPut("/skills", async ([FromBody] UpdateSkillRq rq, AgentSessionBusiness business, CancellationToken ct) =>
        {
            await business.UpdateSkillAsync(rq, ct);
            return Results.NoContent();
        });

        // Todo lo que un cliente necesita de agentes en un solo round-trip (espejo de
        // /api/cache/owl-desktop en the issue tracker).
        agents.MapGet("/cache", async (AgentsCacheBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetAsync(ct)));
    }
}
