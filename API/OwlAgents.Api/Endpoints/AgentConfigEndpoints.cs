using Microsoft.AspNetCore.Mvc;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agent;

namespace OwlAgents.Api.Endpoints;

// Catalogo owl.Agent: "con que proveedor + modelo + prompts arranco". Se publica bajo los dos prefijos
// del servidor de agentes, igual que las sesiones.
internal static class AgentConfigEndpoints
{
    public static void MapAgentConfigEndpoints(this WebApplication app)
    {
        MapGroup(app.MapGroup("/api/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName));
        MapGroup(app.MapGroup("/api/v1/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName).WithTags("agents"));
    }

    private static void MapGroup(RouteGroupBuilder agents)
    {
        agents.MapPost("/configs/search", async ([FromBody] GetAgentConfigsRq rq, AgentConfigBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetAsync(rq, ct)));

        agents.MapPost("/configs", async ([FromBody] AddAgentConfigRq rq, AgentConfigBusiness business, CancellationToken ct)
            => Results.Ok(await business.AddAsync(rq, ct)));

        agents.MapPut("/configs", async ([FromBody] UpdateAgentConfigRq rq, AgentConfigBusiness business, CancellationToken ct) =>
        {
            await business.UpdateAsync(rq, ct);
            return Results.NoContent();
        });

        agents.MapPost("/configs/prompts/search", async ([FromBody] GetAgentPromptsRq rq, AgentConfigBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetPromptsAsync(rq, ct)));

        agents.MapPost("/configs/prompts", async ([FromBody] AssignAgentPromptRq rq, AgentConfigBusiness business, CancellationToken ct)
            => Results.Ok(await business.AssignPromptAsync(rq, ct)));

        agents.MapDelete("/configs/prompts", async ([FromBody] UnassignAgentPromptRq rq, AgentConfigBusiness business, CancellationToken ct) =>
        {
            await business.UnassignPromptAsync(rq, ct);
            return Results.NoContent();
        });

        // Presets de arranque de sesion (owl.AgentSessionConfig, mig. 111): "con que agente, con que
        // prompt y para que estado de ticket". Ruta aparte de /configs, que es el catalogo de agentes.
        agents.MapPost("/session-configs/search", async ([FromBody] GetAgentSessionConfigsRq rq, AgentSessionConfigBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetAsync(rq, ct)));

        agents.MapPost("/session-configs", async ([FromBody] AddAgentSessionConfigRq rq, AgentSessionConfigBusiness business, CancellationToken ct)
            => Results.Ok(await business.AddAsync(rq, ct)));

        agents.MapPut("/session-configs", async ([FromBody] UpdateAgentSessionConfigRq rq, AgentSessionConfigBusiness business, CancellationToken ct) =>
        {
            await business.UpdateAsync(rq, ct);
            return Results.NoContent();
        });

        agents.MapDelete("/session-configs", async ([FromBody] DeleteAgentSessionConfigRq rq, AgentSessionConfigBusiness business, CancellationToken ct) =>
        {
            await business.DeleteAsync(rq, ct);
            return Results.NoContent();
        });
    }
}
