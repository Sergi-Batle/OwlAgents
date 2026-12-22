using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Business.Agents;

/// <summary>CRUD de subscriptions de webhook. Nunca permite administrar la fila global de otro host.</summary>
public sealed class AgentWebhookBusiness
{
    private static readonly HashSet<string> AllowedEvents = new(StringComparer.OrdinalIgnoreCase)
        { "session.status", "session.usage", "session.compaction" };
    private readonly IAgentDbConnectionFactory _factory;
    private readonly AgentWebhookDatabase _webhooks;
    private readonly IAgentCallerContext _caller;

    public AgentWebhookBusiness(IAgentDbConnectionFactory factory, AgentWebhookDatabase webhooks,
        IAgentCallerContext caller)
    {
        _factory = factory; _webhooks = webhooks; _caller = caller;
    }

    public async Task<GetAgentWebhooksRs> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        var rows = await _webhooks.ListOwnedAsync(conn, _caller.OwnerUserId, ct);
        return new GetAgentWebhooksRs { Webhooks = rows.Select(ToRs).ToList() };
    }

    public async Task<CreateAgentWebhookRs> CreateAsync(CreateAgentWebhookRq rq, bool development,
        CancellationToken ct = default)
    {
        var data = await CreateDataAsync(rq.Url, rq.Events, rq.Enabled, development, ct);
        data.WebhookId = Guid.NewGuid().ToString("N");
        data.OwnerUserId = _caller.OwnerUserId;
        data.Secret = GenerateSecret();
        data.CreatedAt = DateTime.UtcNow;
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try { await _webhooks.InsertAsync(conn, tx, data, ct); await tx.CommitAsync(ct); }
        catch { await tx.RollbackAsync(ct); throw; }
        return new CreateAgentWebhookRs { Webhook = ToRs(data), Secret = data.Secret };
    }

    public async Task<UpdateAgentWebhookRs> UpdateAsync(string webhookId, UpdateAgentWebhookRq rq,
        bool development, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        var data = await _webhooks.GetOwnedAsync(conn, webhookId, _caller.OwnerUserId, ct)
            ?? throw new AgentException(AgentErrorCodes.SessionNotFound, "El webhook no existe.");
        var replacement = await CreateDataAsync(rq.Url, rq.Events, rq.Enabled, development, ct);
        data.Url = replacement.Url; data.Events = replacement.Events; data.IsEnabled = replacement.IsEnabled;
        var secret = rq.RotateSecret ? GenerateSecret() : null;
        if (secret is not null) data.Secret = secret;
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try { await _webhooks.UpdateOwnedAsync(conn, tx, data, ct); await tx.CommitAsync(ct); }
        catch { await tx.RollbackAsync(ct); throw; }
        return new UpdateAgentWebhookRs { Webhook = ToRs(data), Secret = secret };
    }

    public async Task DeleteAsync(string webhookId, CancellationToken ct = default)
    {
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await _webhooks.DeleteOwnedAsync(conn, tx, webhookId, _caller.OwnerUserId, ct))
                throw new AgentException(AgentErrorCodes.SessionNotFound, "El webhook no existe.");
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    private static async Task<AgentWebhookData> CreateDataAsync(string? url, IEnumerable<string>? events,
        bool enabled, bool development, CancellationToken ct)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ||
            !(uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
              (development && uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && IsLoopback(uri))))
            throw new InvalidOperationException("La URL del webhook debe ser HTTPS (HTTP solo loopback en Development).");
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("La URL del webhook no puede incluir credenciales ni fragmento.");
        await ValidateDestinationAsync(uri, development, ct);
        var normalizedEvents = (events ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (normalizedEvents.Count == 0 || normalizedEvents.Any(x => !AllowedEvents.Contains(x)))
            throw new InvalidOperationException("Events debe contener uno o mas eventos permitidos.");
        return new AgentWebhookData { Url = uri.AbsoluteUri, Events = string.Join(',', normalizedEvents), IsEnabled = enabled };
    }

    private static bool IsLoopback(Uri uri)
        => uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>Valida cada resolucion para impedir SSRF y rebinding hacia redes del host.</summary>
    public static async Task ValidateDestinationAsync(Uri uri, bool development, CancellationToken ct)
    {
        if (development && uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            IsLoopback(uri))
            return;

        IPAddress[] addresses;
        if (IPAddress.TryParse(uri.DnsSafeHost, out var literal)) addresses = [literal];
        else
        {
            try { addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct); }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new InvalidOperationException("No se pudo resolver el host del webhook.", ex);
            }
        }
        if (addresses.Length == 0 || addresses.Any(IsPrivateOrReserved))
            throw new InvalidOperationException("El webhook no puede apuntar a una red privada o reservada.");
    }

    private static bool IsPrivateOrReserved(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None)) return true;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return bytes[0] is 0 or 10 or 127 ||
                   (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                   (bytes[0] == 192 && (bytes[1] == 0 || bytes[1] == 168)) ||
                   (bytes[0] == 198 && bytes[1] is 18 or 19) || bytes[0] >= 224;
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal ||
               (bytes[0] & 0xFE) == 0xFC || bytes[0] == 0xFF;
    }

    private static string GenerateSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static AgentWebhookRs ToRs(AgentWebhookData row) => new()
    {
        WebhookId = row.WebhookId, Url = row.Url,
        Events = string.IsNullOrWhiteSpace(row.Events) ? [] : row.Events.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(),
        Enabled = row.IsEnabled, CreatedAt = row.CreatedAt, LastAttemptAt = row.LastAttemptAt,
        LastStatus = row.LastStatus, LastError = row.LastError
    };
}
