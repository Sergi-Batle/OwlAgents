using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Agents;

// Traduce los errores del backend a ProblemDetails con un codigo estable. Antes cualquier error de
// negocio salia como 500 opaco (InvalidOperationException), lo que obligaba al cliente a leer el texto.
public sealed class AgentExceptionHandler : IExceptionHandler
{
    private readonly IProblemDetailsService _problems;
    private readonly ILogger<AgentExceptionHandler> _logger;

    public AgentExceptionHandler(IProblemDetailsService problems, ILogger<AgentExceptionHandler> logger)
    {
        _problems = problems;
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception,
        CancellationToken ct)
    {
        // El cliente se fue a mitad de la peticion: no hay nadie a quien responder ni nada que
        // registrar como error. Sin esto, cada wait que el MCP abandona quedaba como 500 en el log.
        if (context.RequestAborted.IsCancellationRequested && IsCancellation(exception))
        {
            _logger.LogDebug("Peticion {Path} cancelada por el cliente.", context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            return true;
        }

        var (status, code) = Classify(exception);
        if (status is null) return false; // no es nuestro: que lo trate el pipeline por defecto (500).

        _logger.LogWarning(exception, "Peticion {Path} rechazada con {Code}.", context.Request.Path, code);
        context.Response.StatusCode = status.Value;
        return await _problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = status,
                Title = code,
                Detail = exception.Message,
                Extensions = { ["code"] = code }
            }
        });
    }

    internal static (int? Status, string Code) Classify(Exception exception) => exception switch
    {
        AgentException { Code: AgentErrorCodes.SessionNotFound or AgentErrorCodes.QuestionNotFound
            or AgentErrorCodes.WaitNotFound or AgentErrorCodes.GroupNotFound } agent
            => (StatusCodes.Status404NotFound, agent.Code),
        AgentException { Code: AgentErrorCodes.QuestionConflict or AgentErrorCodes.WaitConflict
            or AgentErrorCodes.GroupConflict or AgentErrorCodes.RecipientNotActive } agent
            => (StatusCodes.Status409Conflict, agent.Code),
        AgentException { Code: AgentErrorCodes.SenderIdentityInvalid or AgentErrorCodes.AgentMessageForbidden } agent
            => (StatusCodes.Status403Forbidden, agent.Code),
        AgentException { Code: AgentErrorCodes.WaitQuota or AgentErrorCodes.AgentMessageLimit } agent
            => (StatusCodes.Status429TooManyRequests, agent.Code),
        AgentException { Code: AgentErrorCodes.MachineOffline or AgentErrorCodes.WaitsUnavailable
            or AgentErrorCodes.GroupsUnavailable } agent
            => (StatusCodes.Status503ServiceUnavailable, agent.Code),
        AgentException agent => (StatusCodes.Status400BadRequest, agent.Code),
        UnauthorizedAccessException => (StatusCodes.Status401Unauthorized, AgentErrorCodes.Validation),
        // Fallo transitorio de la base, no un bug: 503 + codigo para que el cliente repita en vez de
        // dar por muerta una sesion que esta perfectamente viva.
        Npgsql.NpgsqlException pg when pg.IsTransient => (StatusCodes.Status503ServiceUnavailable, AgentErrorCodes.DatabaseBusy),
        SqlException sql when IsTransient(sql) => (StatusCodes.Status503ServiceUnavailable, AgentErrorCodes.DatabaseBusy),
        // Las validaciones del Business siguen siendo InvalidOperationException: son 400, no 500.
        FluentValidation.ValidationException => (StatusCodes.Status400BadRequest, AgentErrorCodes.Validation),
        InvalidOperationException => (StatusCodes.Status400BadRequest, AgentErrorCodes.Validation),
        _ => (null, AgentErrorCodes.Internal)
    };

    /// <summary>
    /// 3980 es "the batch is aborted... another request is running in the same session": lo deja una
    /// conexion agrupada cuya consulta anterior aborto al cancelarse su peticion. La siguiente
    /// peticion que saca esa conexion del pool falla en el acto aunque la consulta sea correcta. No
    /// esta en la lista transitoria por defecto de SqlClient, por eso se nombra aqui. 596 y 233 son
    /// la misma familia: conexion rota al empezar.
    /// </summary>
    internal static bool IsTransient(int number)
        => number is 1205 or 3980 or 596 or 233 or -2;

    private static bool IsTransient(SqlException exception) => IsTransient(exception.Number);

    private static bool IsCancellation(Exception exception) => exception switch
    {
        OperationCanceledException => true,
        // SqlClient no siempre envuelve la cancelacion en OperationCanceledException: un batch
        // abortado por el token llega como SqlException 3980.
        SqlException sql => IsTransient(sql),
        _ => false
    };
}
