using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Tests;

/// <summary>
/// OwlAgents.Api falsa. Las pruebas de agentes fijan lo que decide owl -proveedor, modelo, thinking,
/// destino y el bucle de espera- sin levantar la API ni arrancar un CLI de agente. Las respuestas se
/// encolan por ruta: asi una espera de tres vueltas se describe como tres respuestas seguidas de
/// <c>sessions/output</c>.
/// </summary>
internal sealed class FakeOwlApiClient : IOwlApiClient
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Queue<object?>> _responses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<object?, object?>> _responders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rutas llamadas, en orden, con el cuerpo enviado (null en los GET).</summary>
    public List<(string Path, object? Body)> Calls { get; } = [];

    public FakeOwlApiClient Enqueue(string path, params object?[] responses)
    {
        lock (_sync)
        {
            var key = Normalize(path);
            if (!_responses.TryGetValue(key, out var queue))
            {
                queue = new Queue<object?>();
                _responses.Add(key, queue);
            }

            foreach (var response in responses)
            {
                queue.Enqueue(response);
            }
        }

        return this;
    }

    /// <summary>
    /// Respuesta calculada a partir del cuerpo recibido. La necesitan las rutas cuya respuesta
    /// depende de QUE se pidio -<c>sessions/output</c> devuelve la sesion del id pedido- y las que
    /// varias llamadas concurrentes atacan a la vez, donde una cola no tiene orden estable.
    /// </summary>
    public FakeOwlApiClient Respond<TRequest>(string path, Func<TRequest, object?> responder)
    {
        lock (_sync)
        {
            _responders[Normalize(path)] = body => responder((TRequest)body!);
        }

        return this;
    }

    /// <summary>Cuerpos enviados a una ruta, tipados, para comprobar lo que owl mando de verdad.</summary>
    public IReadOnlyList<T> BodiesOf<T>(string path)
    {
        lock (_sync)
        {
            return [.. Calls.Where(call => Normalize(call.Path) == Normalize(path))
                .Select(call => call.Body).OfType<T>()];
        }
    }

    public Task<TResponse> GetAsync<TResponse>(string path, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            Calls.Add((path, null));
            return Task.FromResult(Next<TResponse>(path, null));
        }
    }

    public Task<TResponse> PostAsync<TRequest, TResponse>(
        string path, TRequest body, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            Calls.Add((path, body));
            return Task.FromResult(Next<TResponse>(path, body));
        }
    }

    public Task PutAsync<TRequest>(string path, TRequest body, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            Calls.Add((path, body));
            // Una edicion responde 204: lo que la prueba comprueba es el cuerpo enviado.
            return Task.CompletedTask;
        }
    }

    private TResponse Next<TResponse>(string path, object? body)
    {
        var key = Normalize(path);
        if (_responders.TryGetValue(key, out var responder))
        {
            return responder(body) is TResponse computed ? computed : default!;
        }

        if (!_responses.TryGetValue(key, out var queue) || queue.Count == 0)
        {
            // Sin respuesta encolada la prueba estaria comprobando un camino que no describio.
            throw new InvalidOperationException($"FakeOwlApiClient has no queued response for '{key}'.");
        }

        // La ultima respuesta encolada se repite: un bucle de polling no obliga a encolar una
        // respuesta por vuelta cuando lo que se prueba es el corte, no el numero de vueltas.
        var response = queue.Count == 1 ? queue.Peek() : queue.Dequeue();
        return response is TResponse typed ? typed : default!;
    }

    private static string Normalize(string path)
    {
        var value = path.Trim().TrimStart('/');
        var query = value.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? value : value[..query];
    }
}

/// <summary>
/// Un arranque sin espera confirma que la sesion salio de la cola antes de devolver, y para eso lee
/// la sesion una vez mas. Esta extension encola esa lectura con la sesion ya en marcha, que es el
/// caso normal; los tests del arranque lento la encolan a mano con otro estado.
/// </summary>
internal static class FakeOwlApiClientStartExtensions
{
    private const string Output = "api/v1/agents/sessions/output";

    public static FakeOwlApiClient StartConfirmed(
        this FakeOwlApiClient api, string internalSessionId = "s1") =>
        api.Enqueue(Output, new GetSessionOutputRs(
            [], 0, null, new AgentSessionData(
                InternalSessionId: internalSessionId, Status: AgentSessionStatus.Running)));
}

/// <summary>
/// Host determinista. El nombre de maquina decide que fila de owl.AgentMachine es "esta", asi que
/// los tests que cubren esa eleccion no pueden depender del PC donde corran.
/// </summary>
internal sealed class FakeHostIdentity(string machineName = "PRIMARY") : IHostIdentity
{
    public string MachineName { get; } = machineName;

    public string UserName => "primary";

    public string UserDomain => "PRIMARY";

    public string UserProfile => @"C:\work";

    public string Os => "Windows";
}
