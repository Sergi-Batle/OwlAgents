using Microsoft.AspNetCore.Mvc;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agent;

namespace OwlAgents.Api.Endpoints;

internal static class BotEndpoints
{
    public static void MapBotEndpoints(this WebApplication app)
    {
        MapGroup(app.MapGroup("/api/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName));
        MapGroup(app.MapGroup("/api/v1/agents").RequireAuthorization(AgentSessionEndpoints.PolicyName).WithTags("agents"));
    }

    private static void MapGroup(RouteGroupBuilder agents)
    {
        agents.MapPost("/bots/search", async ([FromBody] GetBotsRq rq, BotBusiness business, CancellationToken ct)
            => Results.Ok(await business.GetAsync(rq, ct)));
        agents.MapPost("/bots", async ([FromBody] AddBotRq rq, BotBusiness business, CancellationToken ct)
            => Results.Ok(await business.AddAsync(rq, ct)));
        agents.MapPut("/bots", async ([FromBody] UpdateBotRq rq, BotBusiness business, CancellationToken ct)
            => Results.Ok(await business.UpdateAsync(rq, ct)));
        agents.MapDelete("/bots", async ([FromBody] DeleteBotRq rq, BotBusiness business, CancellationToken ct) =>
        {
            await business.DeleteAsync(rq, ct);
            return Results.NoContent();
        });
    }
}
