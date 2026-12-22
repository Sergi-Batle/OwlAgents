using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Codex;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Infrastructure;
using OwlAgents.Core.Services.Codex;

namespace OwlAgents.Api.Endpoints;

public static class CodexEndpoints
{
    public static WebApplication MapCodexEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/agents/codex/sessions")
            .RequireAuthorization(AgentSessionEndpoints.PolicyName);
        group.AddEndpointFilter(async (context, next) =>
        {
            var services = context.HttpContext.RequestServices;
            var caller = services.GetRequiredService<IAgentCallerContext>();
            if (!AgentNativeSessionAccess.IsAllowed(caller,
                    services.GetRequiredService<IOptions<AgentRuntimeOptions>>().Value))
                return Results.Forbid();
            if (context.HttpContext.Request.RouteValues["threadId"] is string threadId)
            {
                await using var conn = await services.GetRequiredService<IAgentDbConnectionFactory>()
                    .OpenAsync(context.HttpContext.RequestAborted);
                if (await services.GetRequiredService<AgentSessionDatabase>().IsNativeSessionOwnedByAnotherAsync(
                        conn, "codex", threadId, caller.OwnerUserId, context.HttpContext.RequestAborted))
                    return Results.NotFound();
            }
            return await next(context);
        });
        group.MapGet("/recent", async (int? limit, ICodexAppServerSessionManager manager,
            IAgentDbConnectionFactory factory, AgentSessionDatabase sessions, IAgentCallerContext caller,
            CancellationToken ct) =>
        {
            var result = new GetRecentCodexSessionsRs();
            await using var conn = await factory.OpenAsync(ct);
            foreach (var session in await manager.ListRecentSessionsAsync(Math.Clamp(limit ?? 10, 1, 100), ct))
                if (!await sessions.IsNativeSessionOwnedByAnotherAsync(conn, "codex", session.ThreadId, caller.OwnerUserId, ct))
                    result.Sessions.Add(session);
            return Results.Ok(result);
        });
        group.MapPost("/{threadId}/load", async (
            string threadId,
            ICodexAppServerSessionManager manager,
            CancellationToken ct) =>
        {
            await manager.LoadSessionAsync(threadId, ct);
            return Results.NoContent();
        });
        group.MapGet("/{threadId}", async (
            string threadId,
            ICodexAppServerSessionManager manager,
            CancellationToken ct) => Results.Ok(await manager.GetSessionDetailAsync(threadId, ct)));
        // Incremental y compatible con el GET de detalle existente: el cursor es opcional y la
        // La primera llamada devuelve el snapshot completo en Messages con Reset=true.
        group.MapGet("/{threadId}/changes", async (
            string threadId,
            string? cursor,
            ICodexAppServerSessionManager manager,
            CancellationToken ct) => Results.Ok(await manager.GetSessionChangesAsync(threadId, cursor, ct)));
        group.MapGet("/{threadId}/file-changes", async (
            string threadId,
            ICodexAppServerSessionManager manager,
            CancellationToken ct) => Results.Ok(await manager.GetSessionFileChangesAsync(threadId, ct)));
        group.MapPost("/{threadId}/send", async (
            string threadId,
            SendCodexMessageRq request,
            ICodexAppServerSessionManager manager,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Message))
                return Results.BadRequest(new { error = "El mensaje es obligatorio." });
            await manager.SendThreadMessageAsync(threadId, request.Message, ct);
            return Results.NoContent();
        });
        group.MapPost("/{threadId}/stop", async (
            string threadId,
            ICodexAppServerSessionManager manager,
            CancellationToken ct) =>
        {
            await manager.StopThreadAsync(threadId, ct);
            return Results.NoContent();
        });
        return app;
    }
}
