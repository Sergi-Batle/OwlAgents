namespace OwlAgents.Core.Services.Agents;

// Catalogo de codigos de error del subsistema de agentes. Antes eran literales sueltos repartidos por
// LocalAgentRuntime y los managers; el codigo viaja a owl.AgentSession.StatusReason via BridgeErrorEvent
// y sera la base del mapeo a ProblemDetails cuando la API se versione.
public static class AgentErrorCodes
{
    public const string ProviderNotSupported = "PROVIDER_NOT_SUPPORTED";
    public const string NoAgent = "NO_AGENT";
    public const string SendFailed = "SEND_FAILED";
    public const string StopFailed = "STOP_FAILED";
    public const string MachineOffline = "MACHINE_OFFLINE";
    public const string SessionNotFound = "SESSION_NOT_FOUND";
    public const string ExternalSessionMissing = "EXTERNAL_SESSION_MISSING";
    public const string Validation = "VALIDATION";
    public const string QuestionNotFound = "QUESTION_NOT_FOUND";
    public const string QuestionConflict = "QUESTION_CONFLICT";
    public const string WaitNotFound = "WAIT_NOT_FOUND";
    // Misma idempotencyKey de espera con otro contenido.
    public const string WaitConflict = "WAIT_CONFLICT";
    // Cuota de esperas abiertas del propietario agotada.
    public const string WaitQuota = "WAIT_QUOTA";
    // Falta owl.AgentWait (migracion 117 sin aplicar): el resto de la API sigue funcionando.
    public const string WaitsUnavailable = "WAITS_UNAVAILABLE";
    // Grupos de agentes (mig. 118). Un grupo de otro propietario es GROUP_NOT_FOUND, como las sesiones.
    public const string GroupNotFound = "GROUP_NOT_FOUND";
    // Pertenencia incoherente: ciclo, padre de otro grupo, mover una sesion con hijos...
    public const string GroupConflict = "GROUP_CONFLICT";
    // Falta la migracion 118: las sesiones siguen funcionando, los grupos no.
    public const string GroupsUnavailable = "GROUPS_UNAVAILABLE";
    // senderSessionId sin credencial de sesion valida: nunca se acepta como identidad.
    public const string SenderIdentityInvalid = "SENDER_IDENTITY_INVALID";
    // Remitente y destinatario no comparten grupo, o la politica del grupo no lo permite.
    public const string AgentMessageForbidden = "AGENT_MESSAGE_FORBIDDEN";
    // Cadena de respuestas demasiado larga o demasiados mensajes por minuto: corta bucles.
    public const string AgentMessageLimit = "AGENT_MESSAGE_LIMIT";
    // El destinatario no puede recibir ahora (terminal o desconocido). Un mensaje entre agentes
    // nunca reanuda ni arranca una sesion.
    public const string RecipientNotActive = "RECIPIENT_NOT_ACTIVE";
    public const string Internal = "INTERNAL";

    /// <summary>
    /// Fallo transitorio de la base: la peticion no llego a ejecutarse y repetirla vale. Lo provoca
    /// una conexion agrupada que otra peticion dejo con un batch abortado (SqlException 3980).
    /// </summary>
    public const string DatabaseBusy = "DATABASE_BUSY";

    // Los codigos de arranque son por proveedor (CLAUDE_START_FAILED, CODEX_START_FAILED...) y ya
    // estan persistidos en sesiones historicas: se componen, no se sustituyen.
    public static string StartFailed(string? providerKey)
        => string.IsNullOrWhiteSpace(providerKey)
            ? "START_FAILED"
            : $"{providerKey.Trim().ToUpperInvariant().Replace('-', '_')}_START_FAILED";
}

// Error de negocio del subsistema de agentes con codigo estable. Retryable distingue el fallo
// transitorio (la sesion sigue viva) del definitivo (la sesion pasa a Failed).
public sealed class AgentException : Exception
{
    public AgentException(string code, string message, bool retryable = false, Exception? inner = null)
        : base(message, inner)
    {
        Code = string.IsNullOrWhiteSpace(code) ? AgentErrorCodes.Internal : code.Trim();
        Retryable = retryable;
    }

    public string Code { get; }
    public bool Retryable { get; }
}
