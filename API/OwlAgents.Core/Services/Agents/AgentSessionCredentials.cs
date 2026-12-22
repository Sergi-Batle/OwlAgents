using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;

namespace OwlAgents.Core.Services.Agents;

// Credenciales ligadas a una sesion para los mensajes entre agentes (mig. 118).
//
// Todos los agentes de un propietario hablan con la API con la MISMA API key, asi que "soy la sesion X"
// no se puede creer porque si: senderSessionId solo vale con el senderToken de X. El token es un HMAC
// del servidor sobre (propietario, sesion): no se guarda en SQL, no lo devuelve ningun listado y solo
// viaja dentro de la entrada que el runtime entrega a ESA sesion (contexto de arranque y sobres de
// mensaje). La salida persistida y el Prompt guardado lo llevan redactado.
//
// Limite conocido: un agente con shell en el mismo host y usuario de Windows puede leer transcripts
// nativos o el fichero del secreto. Esto evita la suplantacion trivial (pasar el id de otro) y la
// confusion entre agentes; no es un aislamiento frente a un proceso local hostil.
public sealed class AgentSessionCredentials
{
    public const string TokenPrefix = "owls1.";
    public const string ReplyHandlePrefix = "owlr1.";
    // Placeholder con el que se persiste el token en salida, prompt y colas visibles.
    public const string RedactedToken = "<tu senderToken>";
    private static readonly TimeSpan ReplyHandleLifetime = TimeSpan.FromDays(7);

    private readonly byte[] _key;

    public AgentSessionCredentials(IOptions<AgentRuntimeOptions> options,
        ILogger<AgentSessionCredentials>? logger = null)
    {
        var secret = options.Value.SessionTokenSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            // Sin secreto persistido las credenciales mueren con el proceso. No rompe nada: cada
            // entrega posterior lleva la credencial nueva, pero un agente con la antigua tendra que
            // esperar al siguiente mensaje.
            (logger ?? NullLogger<AgentSessionCredentials>.Instance).LogWarning(
                "Agents:SessionTokenSecret vacio: las credenciales de sesion se invalidan al reiniciar la API.");
            _key = RandomNumberGenerator.GetBytes(32);
        }
        else
        {
            _key = SHA256.HashData(Encoding.UTF8.GetBytes(secret.Trim()));
        }
    }

    // Solo tests.
    public AgentSessionCredentials(string secret)
        => _key = SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    public string IssueSessionToken(string ownerUserId, string internalSessionId)
        => TokenPrefix + Base64Url(Sign("session|" + ownerUserId + "|" + internalSessionId));

    public bool VerifySessionToken(string ownerUserId, string internalSessionId, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(internalSessionId)) return false;
        var expected = IssueSessionToken(ownerUserId, internalSessionId);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token.Trim()));
    }

    // Asa de respuesta: firmada, dice quien escribio (From), quien puede responder con ella (To), en
    // que grupo y en que salto de la cadena va. Sin estado en SQL: el servidor la verifica al recibirla.
    public string IssueReplyHandle(AgentReplyHandle handle)
    {
        var payload = handle with
        {
            ExpiresAt = handle.ExpiresAt == 0
                ? DateTimeOffset.UtcNow.Add(ReplyHandleLifetime).ToUnixTimeSeconds()
                : handle.ExpiresAt
        };
        var body = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload, HandleJson));
        return ReplyHandlePrefix + body + "." + Base64Url(Sign("reply|" + body));
    }

    public AgentReplyHandle? ReadReplyHandle(string? value, DateTimeOffset? now = null)
    {
        var text = (value ?? "").Trim();
        if (!text.StartsWith(ReplyHandlePrefix, StringComparison.Ordinal)) return null;
        var parts = text[ReplyHandlePrefix.Length..].Split('.');
        if (parts.Length != 2) return null;
        byte[] signature, body;
        try
        {
            signature = FromBase64Url(parts[1]);
            body = FromBase64Url(parts[0]);
        }
        catch (FormatException) { return null; }
        if (!CryptographicOperations.FixedTimeEquals(signature, Sign("reply|" + parts[0]))) return null;

        AgentReplyHandle? handle;
        try { handle = JsonSerializer.Deserialize<AgentReplyHandle>(body, HandleJson); }
        catch (JsonException) { return null; }
        if (handle is null || string.IsNullOrWhiteSpace(handle.From) || string.IsNullOrWhiteSpace(handle.To))
            return null;
        return handle.ExpiresAt < (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() ? null : handle;
    }

    private byte[] Sign(string value)
    {
        using var hmac = new HMACSHA256(_key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(value));
    }

    private static readonly JsonSerializerOptions HandleJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException() };
        return Convert.FromBase64String(padded);
    }
}

// Contenido firmado de un replyHandle. Nombres cortos: viaja dentro del texto del mensaje.
public sealed record AgentReplyHandle(
    [property: JsonPropertyName("o")] string Owner,
    [property: JsonPropertyName("g")] int GroupId,
    [property: JsonPropertyName("f")] string From,
    [property: JsonPropertyName("t")] string To,
    [property: JsonPropertyName("h")] int Hop,
    [property: JsonPropertyName("m")] string MessageId,
    [property: JsonPropertyName("e")] long ExpiresAt = 0);

// Ventana deslizante en memoria por remitente. Corta tormentas de mensajes entre agentes que se
// contestan en bucle sin cadena de replyHandle (cada uno empezando conversaciones nuevas).
public sealed class AgentMessageRateLimiter
{
    private readonly ConcurrentDictionary<string, Queue<long>> _windows = new(StringComparer.Ordinal);

    public bool TryAcquire(string key, int maxPerMinute, DateTimeOffset? now = null)
    {
        if (maxPerMinute <= 0) return true;
        var ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
        var window = _windows.GetOrAdd(key, _ => new Queue<long>());
        lock (window)
        {
            while (window.Count > 0 && ticks - window.Peek() >= TimeSpan.TicksPerMinute) window.Dequeue();
            if (window.Count >= maxPerMinute) return false;
            window.Enqueue(ticks);
            return true;
        }
    }
}
