using Microsoft.AspNetCore.Mvc;
using OwlAgents.Contracts.Prompts;
using OwlAgents.Core.Business.Prompt;

namespace OwlAgents.Api.Endpoints;

// Biblioteca de prompts del servidor de agentes (owl.Prompt). Antes vivia en OwlCore
// bajo /api/prompts; con el corte the issue tracker/OwlAgents pasa a la superficie de agentes, porque un prompt es
// la plantilla con la que se arranca una sesion. La sustitucion de {{TASK}} sigue siendo cosa de the issue tracker.
internal static class PromptEndpoints
{
    public static void MapPromptEndpoints(this WebApplication app)
    {
        MapGroup(app.MapGroup("/api/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName));
        MapGroup(app.MapGroup("/api/v1/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName).WithTags("agents"));
    }

    private static void MapGroup(RouteGroupBuilder agents)
    {
        agents.MapPost("/prompts/search", async ([FromBody] GetPromptsRq rq, PromptBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetPromptsAsync(rq, ct)));

        // Un prompt por id: lo consume the issue tracker para componer el prompt del ticket.
        agents.MapGet("/prompts/{promptId:int}", async (int promptId, PromptBusiness business, CancellationToken ct)
            => await business.GetPromptAsync(promptId, ct) is { } prompt
                ? Results.Ok(prompt)
                : Results.NotFound());

        agents.MapPost("/prompts", async ([FromBody] AddPromptRq rq, PromptBusiness business, CancellationToken ct)
            => Results.Ok(await business.AddPromptAsync(rq, ct)));

        agents.MapPut("/prompts", async ([FromBody] UpdatePromptRq rq, PromptBusiness business, CancellationToken ct) =>
        {
            await business.UpdatePromptAsync(rq, ct);
            return Results.NoContent();
        });

        agents.MapDelete("/prompts", async ([FromBody] DeletePromptRq rq, PromptBusiness business, CancellationToken ct) =>
        {
            await business.DeletePromptAsync(rq, ct);
            return Results.NoContent();
        });
    }
}
