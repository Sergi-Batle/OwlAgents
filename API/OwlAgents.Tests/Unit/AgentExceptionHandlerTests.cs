using Microsoft.AspNetCore.Http;
using OwlAgents.Api.Agents;
using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

// La clasificacion de errores de la API. El caso que importa aqui es el 500 intermitente: una
// conexion agrupada que otra peticion dejo con el batch abortado hace fallar la siguiente consulta
// con SqlException 3980 aunque la consulta sea correcta y la sesion este viva. Sale como 503 con
// codigo para que el cliente repita, no como 500 opaco que se lee como "la sesion murio".
public sealed class AgentExceptionHandlerTests
{
    [Theory]
    [InlineData(1205)]   // deadlock victim after bounded read retries
    [InlineData(3980)]   // batch abortado por la cancelacion de otra peticion
    [InlineData(596)]    // no se puede continuar la ejecucion: la conexion se rompio
    [InlineData(233)]    // conexion cerrada al abrirla
    [InlineData(-2)]     // timeout del cliente
    public void ATransientSqlFailureIsRecognised(int number)
        => Assert.True(AgentExceptionHandler.IsTransient(number));

    // Un error real de SQL (sintaxis, permisos, constraint) no es transitorio: no hay nada que
    // repetir y esconderlo detras de un 503 haria que el cliente reintentara en vano.
    [Theory]
    [InlineData(2627)]   // violacion de clave unica
    [InlineData(208)]    // objeto invalido
    [InlineData(229)]    // permiso denegado
    public void APermanentSqlFailureIsNotTransient(int number)
        => Assert.False(AgentExceptionHandler.IsTransient(number));

    [Fact]
    public void BusinessValidationsStayA400()
    {
        var (status, code) = Classify(new InvalidOperationException("InternalSessionId es obligatorio."));

        Assert.Equal(StatusCodes.Status400BadRequest, status);
        Assert.Equal(AgentErrorCodes.Validation, code);
    }

    [Fact]
    public void AMissingSessionIsA404WithItsOwnCode()
    {
        var (status, code) = Classify(
            new AgentException(AgentErrorCodes.SessionNotFound, "no existe"));

        Assert.Equal(StatusCodes.Status404NotFound, status);
        Assert.Equal(AgentErrorCodes.SessionNotFound, code);
    }

    // Esperas durables: una espera ajena o inexistente es 404, la misma key con otro contenido 409,
    // la cuota 429 y la migracion 117 sin aplicar 503 (el resto de la API sigue respondiendo).
    [Theory]
    [InlineData(AgentErrorCodes.WaitNotFound, StatusCodes.Status404NotFound)]
    [InlineData(AgentErrorCodes.WaitConflict, StatusCodes.Status409Conflict)]
    [InlineData(AgentErrorCodes.WaitQuota, StatusCodes.Status429TooManyRequests)]
    [InlineData(AgentErrorCodes.WaitsUnavailable, StatusCodes.Status503ServiceUnavailable)]
    public void DurableWaitErrorsKeepStableStatusCodes(string agentCode, int expected)
    {
        var (status, code) = Classify(new AgentException(agentCode, "espera"));

        Assert.Equal(expected, status);
        Assert.Equal(agentCode, code);
    }

    private static (int? Status, string Code) Classify(Exception exception)
        => AgentExceptionHandler.Classify(exception);
}
