using System.Net;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Tests;

// Un 500 aislado de OwlAgents.Api no prueba que la sesion este mal: lo provoca una conexion agrupada
// que otra peticion dejo con un batch de SQL abortado (SqlException 3980), y a la siguiente lectura
// la misma consulta responde. Sin reintentar, ese 500 hacia dar por muerto un pool que trabajaba con
// normalidad. Repetir SOLO vale en lecturas: arrancar o mandar un turno dos veces duplica trabajo.
public sealed class OwlApiClientRetryTests
{
    private const string Output = "api/v1/agents/sessions/output";
    private const string Start = "api/v1/agents/sessions/start";

    [Fact]
    public async Task ATransientServerErrorOnAReadIsRetriedInsteadOfFailingTheCall()
    {
        var handler = new SequenceHandler(
            Fail(HttpStatusCode.InternalServerError),
            Json("""{"lastSeq":7}"""));
        using var client = Client(handler);

        var response = await client.PostAsync<GetSessionOutputRq, GetSessionOutputRs>(
            Output, new GetSessionOutputRq { InternalSessionId = "s1" }, CancellationToken.None);

        Assert.Equal(7, response.LastSeq);
        Assert.Equal(2, handler.Attempts);
    }

    [Fact]
    public async Task AServerErrorThatNeverClearsStillFailsWithItsDetail()
    {
        var handler = new SequenceHandler(
            Fail(HttpStatusCode.InternalServerError),
            Fail(HttpStatusCode.InternalServerError),
            Fail(HttpStatusCode.InternalServerError),
            Fail(HttpStatusCode.InternalServerError),
            Fail(HttpStatusCode.InternalServerError),
            Fail(HttpStatusCode.InternalServerError),
            Fail(HttpStatusCode.InternalServerError));
        using var client = Client(handler);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PostAsync<GetSessionOutputRq, GetSessionOutputRs>(
                Output, new GetSessionOutputRq { InternalSessionId = "s1" }, CancellationToken.None));

        Assert.Contains("500", exception.Message);
        Assert.Equal(7, handler.Attempts);
    }

    [Fact]
    public async Task AReadSurvivesTheTransientBusyWindowThatPreviouslyAbortedLongWaits()
    {
        var handler = new SequenceHandler(
            Fail(HttpStatusCode.ServiceUnavailable),
            Fail(HttpStatusCode.ServiceUnavailable),
            Fail(HttpStatusCode.ServiceUnavailable),
            Fail(HttpStatusCode.ServiceUnavailable),
            Fail(HttpStatusCode.ServiceUnavailable),
            Fail(HttpStatusCode.ServiceUnavailable),
            Json("""{"lastSeq":42}"""));
        using var client = Client(handler);

        var response = await client.PostAsync<GetSessionOutputRq, GetSessionOutputRs>(
            Output, new GetSessionOutputRq { InternalSessionId = "s1" }, CancellationToken.None);

        Assert.Equal(42, response.LastSeq);
        Assert.Equal(7, handler.Attempts);
    }

    // Arrancar no es idempotente a nivel de transporte: el segundo intento crearia otra sesion.
    [Fact]
    public async Task AStartIsNeverRepeatedAfterAServerError()
    {
        var handler = new SequenceHandler(
            Fail(HttpStatusCode.InternalServerError),
            Json("""{"session":{"internalSessionId":"s1"}}"""));
        using var client = Client(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PostAsync<StartSessionRq, StartSessionRs>(
                Start, new StartSessionRq(), CancellationToken.None));

        Assert.Equal(1, handler.Attempts);
    }

    // Un 4xx es una respuesta, no un fallo transitorio: repetirla solo retrasa el error.
    [Fact]
    public async Task AClientErrorIsNotRetried()
    {
        var handler = new SequenceHandler(Fail(HttpStatusCode.NotFound), Json("{}"));
        using var client = Client(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PostAsync<GetSessionOutputRq, GetSessionOutputRs>(
                Output, new GetSessionOutputRq { InternalSessionId = "s1" }, CancellationToken.None));

        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData("api/v1/agents/sessions/output", true)]
    [InlineData("api/v1/agents/sessions/search", true)]
    [InlineData("api/v1/agents/sessions/file-changes", true)]
    [InlineData("api/v1/agents/llmtypes", true)]
    [InlineData("api/v1/agents/sessions/start", false)]
    [InlineData("api/v1/agents/sessions/send", false)]
    [InlineData("api/v1/agents/sessions/stop", false)]
    [InlineData("api/v1/agents/sessions/model", false)]
    public void OnlyReadPathsAreRepeatable(string path, bool expected)
        => Assert.Equal(expected, OwlApiClient.IsReadPath(path));

    private static OwlApiClient Client(HttpMessageHandler handler) =>
        new(
            OwlOptions.FromEnvironment() with { ApiBaseUrl = new Uri("http://localhost:5081/") },
            new HttpClient(handler),
            ownsHttpClient: true);

    private static HttpResponseMessage Fail(HttpStatusCode status) =>
        new(status) { Content = new StringContent("boom") };

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };

    /// <summary>Devuelve las respuestas dadas en orden y cuenta cuantas veces se llamo de verdad.</summary>
    private sealed class SequenceHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int _index;

        public int Attempts => _index;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_index >= responses.Length)
            {
                throw new InvalidOperationException("SequenceHandler ran out of responses.");
            }

            return Task.FromResult(responses[_index++]);
        }
    }
}
