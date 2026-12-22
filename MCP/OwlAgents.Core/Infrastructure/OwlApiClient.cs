using System.Net.Http.Json;
using System.Text.Json;
using OwlAgents.Core.Configuration;

namespace OwlAgents.Core.Infrastructure;

/// <summary>
/// Transporte contra OwlAgents.Api. La interfaz existe para poder probar la logica de agentes sin
/// levantar la API, igual que <see cref="IOwlGitRunner"/> permite probar el estado de codigo sin
/// ejecutar git.
/// </summary>
public interface IOwlApiClient
{
    Task<TResponse> GetAsync<TResponse>(string path, CancellationToken cancellationToken);

    Task<TResponse> PostAsync<TRequest, TResponse>(
        string path, TRequest body, CancellationToken cancellationToken);

    /// <summary>Escritura sin cuerpo de respuesta (204), como la edicion de un prompt.</summary>
    Task PutAsync<TRequest>(string path, TRequest body, CancellationToken cancellationToken);
}

/// <summary>
/// Cliente JSON de OwlAgents.Api. Los comandos de ticket de <c>owl</c> siguen leyendo OwlAgents
/// directamente; esta clase existe solo para el motor de sesiones de agente, que vive detras de la
/// API porque es quien tiene los CLI de claude/codex/pi/grok y sus credenciales.
/// </summary>
public sealed class OwlApiClient : IOwlApiClient, IDisposable
{
    /// <summary>
    /// Web defaults = camelCase y lectura case-insensitive, que es exactamente lo que hace la
    /// minimal API del backend. Los nulos no se envian para no pisar los defaults del contrato.
    /// </summary>
    internal static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Uri _baseUrl;

    public OwlApiClient(OwlOptions options)
        : this(options, new HttpClient(), ownsHttpClient: true)
    {
    }

    internal OwlApiClient(OwlOptions options, HttpClient http, bool ownsHttpClient)
    {
        ArgumentNullException.ThrowIfNull(options);
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _ownsHttpClient = ownsHttpClient;
        _baseUrl = options.ApiBaseUrl;
        _http.BaseAddress = options.ApiBaseUrl;
        _http.Timeout = options.ApiTimeout;
        if (options.ApiKey is { Length: > 0 } key)
        {
            // Con Agents:RequireApiKey = false la API esta abierta y esto sobra; mandarlo igual deja
            // el CLI listo para el dia que se active sin cambiar de comando.
            _http.DefaultRequestHeaders.Authorization = new("Bearer", key);
        }
    }

    public async Task<TResponse> GetAsync<TResponse>(string path, CancellationToken cancellationToken)
    {
        // Un GET no muta nada, asi que siempre se puede repetir.
        using var response = await SendAsync(
            () => _http.GetAsync(Relative(path), cancellationToken), path, cancellationToken, retryable: true);
        return await ReadAsync<TResponse>(response, path, cancellationToken);
    }

    public async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path, TRequest body, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            () => _http.PostAsJsonAsync(Relative(path), body, JsonOptions, cancellationToken),
            path,
            cancellationToken,
            IsReadPath(path));
        return await ReadAsync<TResponse>(response, path, cancellationToken);
    }

    public async Task PutAsync<TRequest>(string path, TRequest body, CancellationToken cancellationToken)
    {
        // Una edicion no se reintenta sola: el 503 transitorio lo ve el llamador y decide.
        var response = await SendAsync(
            () => _http.PutAsJsonAsync(Relative(path), body, JsonOptions, cancellationToken),
            path,
            cancellationToken,
            retryable: false);
        // SendAsync ya convierte un 4xx/5xx en excepcion; un 204 sin cuerpo es el exito esperado.
        response.Dispose();
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }

    private static string Relative(string path) => path.TrimStart('/');

    /// <summary>
    /// Rutas POST que en realidad son lecturas y por tanto se pueden repetir. Todas terminan en un
    /// verbo de consulta; el cuerpo POST solo existe porque el filtro no cabe en la query string.
    /// Arrancar, mandar un turno o parar NO estan aqui: repetirlas duplicaria trabajo real.
    /// </summary>
    internal static bool IsReadPath(string path)
    {
        var value = Relative(path);
        var query = value.IndexOf('?');
        if (query >= 0)
        {
            value = value[..query];
        }

        return value.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/output", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/questions", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/file-changes", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/waits/result", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/providers", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/capabilities", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith("/llmtypes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reintentos de un 5xx en una lectura. Un batch de SQL abortado por la cancelacion de OTRA
    /// peticion deja la conexion agrupada en un estado que hace fallar a la siguiente con un 500
    /// inmediato (SqlException 3980). Es transitorio y no deterministico: a la segunda lectura la
    /// misma consulta responde. Sin esto, un 500 aislado hacia dar por muerta una sesion viva.
    /// </summary>
    // Las lecturas de espera son polling: una colision breve con el escritor de transcript no debe
    // cortar una espera de hasta dos horas. Se conserva un presupuesto corto (15.75 s) y backoff
    // exponencial para no convertir varios clientes esperando en una tormenta contra SQL.
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    private async Task<HttpResponseMessage> SendAsync(
        Func<Task<HttpResponseMessage>> send, string path, CancellationToken cancellationToken, bool retryable)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await send();
            }
            catch (HttpRequestException exception)
            {
                // La causa habitual no es un bug del CLI: es la API parada. Decirlo con la URL evita
                // mandar a nadie a leer una traza de sockets.
                throw new InvalidOperationException(
                    $"OwlAgents.Api no responde en {_baseUrl}. Arranca la API o ajusta OWLAGENTS_API_URL. ({exception.Message})",
                    exception);
            }
            catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"OwlAgents.Api no respondio a tiempo en {_baseUrl}{Relative(path)} (OWLAGENTS_API_TIMEOUT_SECONDS).",
                    exception);
            }

            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            if (retryable && (int)response.StatusCode >= 500 && attempt < RetryDelays.Length)
            {
                response.Dispose();
                await Task.Delay(RetryDelays[attempt], cancellationToken);
                continue;
            }

            var detail = await DescribeFailureAsync(response, cancellationToken);
            response.Dispose();
            throw new InvalidOperationException(detail);
        }
    }

    private static async Task<TResponse> ReadAsync<TResponse>(
        HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent ||
            response.Content.Headers.ContentLength is 0)
        {
            // /sessions/send y /sessions/stop responden 204: el resultado util es el estado que se
            // consulta despues, no el cuerpo.
            return default!;
        }

        var value = await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken);
        if (value is null)
        {
            throw new InvalidDataException($"OwlAgents.Api devolvio un cuerpo vacio en {path}.");
        }

        return value;
    }

    /// <summary>
    /// Los errores del modulo de agentes llegan como ProblemDetails con un <c>code</c> estable
    /// (AGENTS_API.md). Se conserva ese codigo en el mensaje: es lo que distingue un workspace
    /// invalido de un proveedor no autenticado.
    /// </summary>
    private async Task<string> DescribeFailureAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var body = "";
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            body = "";
        }

        if (body.Length > 0)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var code = ReadString(document.RootElement, "code");
                    var detail = ReadString(document.RootElement, "detail")
                        ?? ReadString(document.RootElement, "title");
                    if (code is not null || detail is not null)
                    {
                        var text = code is not null && detail is not null
                            ? $"{code}: {detail}"
                            : code ?? detail!;
                        return $"OwlAgents.Api {status}: {text}";
                    }
                }
            }
            catch (JsonException)
            {
                // No era ProblemDetails; cae al texto crudo recortado.
            }
        }

        var trimmed = body.Length > 300 ? body[..300] + "..." : body;
        return trimmed.Length > 0
            ? $"OwlAgents.Api {status} {response.ReasonPhrase}: {trimmed}"
            : $"OwlAgents.Api {status} {response.ReasonPhrase}.";
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
