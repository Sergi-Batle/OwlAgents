using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Api.Agents;

// Autenticacion por API key para la superficie de agentes: cabecera `Authorization: Bearer <token>`
// (o `X-Owl-Api-Key`). El token en claro no se persiste: se compara su SHA-256 contra
// owl.AgentApiClient.TokenHash (mig. 027), igual que ya se hacia con los tokens de maquina.
//
// El cliente autenticado aporta el OwnerUserId con el que se crean y se leen sus sesiones.
public sealed class AgentApiKeyHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "AgentApiKey";
    public const string ApiKeyHeader = "X-Owl-Api-Key";
    public const string ClientIdClaim = "owl:client_id";
    public const string OwnerClaim = "owl:owner";
    public const string ScopeClaim = "owl:scope";

    private readonly IAgentApiKeyStore _store;

    public AgentApiKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, IAgentDbConnectionFactory factory, AgentApiClientDatabase clients, IAgentApiKeyStore? store = null)
        : base(options, logger, encoder)
    {
        // Existing production DI needs no registration change. The optional trusted store seam
        // lets offline tests run this SAME handler/scheme without a SQL connection or alternate auth.
        _store = store ?? new SqlAgentApiKeyStore(factory, clients);
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ReadToken(Request);
        // Sin credencial no es un fallo: deja pasar como anonimo y que decida la autorizacion del
        // endpoint (con RequireApiKey=false la API sigue siendo abierta, como hasta ahora).
        if (token is null) return AuthenticateResult.NoResult();

        var readOnly = VisualReadOnlyAuthentication.IsOptedIn(Context);
        // Wrong routing/missing opt-in on a protected visual GET must DENY, not accidentally
        // UPDATE LastSeen before discovering the metadata endpoint. Paths never grant the opt-in.
        if (!readOnly && VisualReadOnlyAuthentication.IsProtectedReadPath(Context))
            return AuthenticateResult.Fail("Visual authentication endpoint unavailable.");
        var hash = HashToken(token);
        if (readOnly) return await AuthenticateReadOnly(hash);

        await using var session = await _store.OpenAsync(Context.RequestAborted);
        var client = await session.GetByTokenHashAsync(hash, Context.RequestAborted);
        if (client is null || !client.IsEnabled) return AuthenticateResult.Fail("API key no valida.");
        var ticket = Ticket(client);
        // Preserve normal endpoint semantics: same original lookup, claims and best-effort UPDATE.
        try { await session.TouchAsync(client.ClientId, DateTime.UtcNow, Context.RequestAborted); }
        catch (Exception ex) { Logger.LogDebug(ex, "No se pudo actualizar LastSeenAt del cliente API."); }
        return ticket;
    }

    private async Task<AuthenticateResult> AuthenticateReadOnly(string hash)
    {
        var from = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Context.RequestAborted,
            Context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        timeout.CancelAfter(VisualApiKeyValidationPool.MaximumAge);
        try
        {
            var client = await VisualApiKeyValidationPool.ReadAsync(_store, hash, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (client is null || !client.IsEnabled)
            {
                VisualApiKeyValidationPool.ObserveInvalid(Context, _store, hash, from);
                return AuthenticateResult.Fail("API key no valida.");
            }
            var ticket = Ticket(client); // ORIGINAL claims/scopes; no read-only role or bypass.
            var lease = VisualApiKeyValidationPool.Attach(Context, _store, hash, client, from);
            if (lease is null) return AuthenticateResult.Fail("Visual credential validation unavailable.");
            Context.Features.Set<IVisualApiKeyLease>(lease);
            Context.Response.RegisterForDispose(lease);
            return ticket;
        }
        catch (OperationCanceledException) when (Context.RequestAborted.IsCancellationRequested) { throw; }
        catch
        {
            VisualApiKeyValidationPool.ObserveInvalid(Context, _store, hash, from);
            // Never leak SQL/store exceptions, hashes, credentials or stale-allow on failure.
            return AuthenticateResult.Fail("Visual credential validation unavailable.");
        }
    }

    private static AuthenticateResult Ticket(AgentApiClientData client)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, client.ClientId),
            new(ClaimTypes.Name, client.Name),
            new(ClientIdClaim, client.ClientId),
            new(OwnerClaim, client.OwnerUserId)
        };
        foreach (var scope in (client.Scopes ?? "").Split(',',
                     StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            claims.Add(new Claim(ScopeClaim, scope));

        var identity = new ClaimsIdentity(claims, SchemeName);
        return AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    private static string? ReadToken(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var value = header["Bearer ".Length..].Trim();
            if (value.Length > 0) return value;
        }

        var apiKey = request.Headers[ApiKeyHeader].ToString().Trim();
        return apiKey.Length > 0 ? apiKey : null;
    }

    private static string HashToken(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
