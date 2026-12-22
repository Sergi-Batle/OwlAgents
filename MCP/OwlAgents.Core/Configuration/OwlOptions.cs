namespace OwlAgents.Core.Configuration;

/// <summary>
/// Startup configuration shared by the <c>owlagents</c> CLI and the OwlAgents MCP server. Everything
/// here is about reaching OwlAgents.Api: the session engine, its providers and their CLIs live behind
/// that host, which is the one holding the credentials.
/// </summary>
/// <remarks>
/// Session requests go through the public OwlAgents API.
/// </remarks>
public sealed record OwlOptions(
    Uri ApiBaseUrl,
    string? ApiKey,
    TimeSpan ApiTimeout,
    TimeSpan AgentWaitTimeout,
    TimeSpan AgentPollInterval,
    TimeSpan AgentStartConfirmation)
{
    public int AgentOutputMaxBytes { get; init; } = 512 * 1024;
    public int AgentOutputMaxRows { get; init; } = 2000;
    /// <summary>Loopback URL of the OwlAgents API.</summary>
    public const string DefaultApiBaseUrl = "http://localhost:5081";

    public static OwlOptions FromEnvironment()
    {
        var apiKey = Read("OWLAGENTS_API_KEY", "OWL_API_KEY");

        return new OwlOptions(
            ParseApiBaseUrl(Read("OWLAGENTS_API_URL", "OWL_API_URL")),
            string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim(),
            TimeSpan.FromSeconds(ParseBoundedInt("OWLAGENTS_API_TIMEOUT_SECONDS", "OWL_API_TIMEOUT_SECONDS", 100, 5, 600)),
            TimeSpan.FromSeconds(ParseBoundedInt("OWLAGENTS_WAIT_SECONDS", "OWL_AGENT_WAIT_SECONDS", 900, 5, 7200)),
            TimeSpan.FromMilliseconds(ParseBoundedInt("OWLAGENTS_POLL_MS", "OWL_AGENT_POLL_MS", 1000, 200, 15000)),
            // Confirmacion de arranque: cuanto espera start a que el runtime saque la sesion de la
            // cola antes de devolver. No es la espera del turno, que sigue siendo cosa de wait.
            TimeSpan.FromSeconds(ParseBoundedInt(
                "OWLAGENTS_START_CONFIRM_SECONDS", "OWL_AGENT_START_CONFIRM_SECONDS", 20, 0, 120)))
        {
            AgentOutputMaxBytes = ParseBoundedInt("OWLAGENTS_OUTPUT_MAX_BYTES", "OWLAGENTS_OUTPUT_MAX_BYTES", 512 * 1024, 4096, 64 * 1024 * 1024),
            AgentOutputMaxRows = ParseBoundedInt("OWLAGENTS_OUTPUT_MAX_ROWS", "OWLAGENTS_OUTPUT_MAX_ROWS", 2000, 1, 100000)
        };
    }

    /// <summary>
    /// Nombre nuevo con prefijo <c>OWLAGENTS_</c> y, detras, el historico <c>OWL_</c> del MCP unico
    /// for compatibility with older client installations.
    /// </summary>
    private static string? Read(string name, string legacyName)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            ? Environment.GetEnvironmentVariable(legacyName)
            : value;
    }

    internal static Uri ParseApiBaseUrl(string? raw)
    {
        var value = string.IsNullOrWhiteSpace(raw) ? DefaultApiBaseUrl : raw.Trim();
        // La barra final importa: sin ella, un BaseAddress con path se come el ultimo segmento al
        // combinar la ruta relativa.
        if (!value.EndsWith('/'))
        {
            value += "/";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("OWLAGENTS_API_URL must be an absolute HTTP or HTTPS URL.");
        }

        return uri;
    }

    private static int ParseBoundedInt(string name, string legacyName, int fallback, int minimum, int maximum)
    {
        var raw = Read(name, legacyName);
        if (raw is null)
        {
            return fallback;
        }

        if (!int.TryParse(raw, out var value) || value < minimum || value > maximum)
        {
            throw new InvalidOperationException($"{name} must be an integer from {minimum} to {maximum}.");
        }

        return value;
    }
}
