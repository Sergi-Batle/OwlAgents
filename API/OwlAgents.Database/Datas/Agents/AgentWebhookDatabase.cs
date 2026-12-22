using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

// Acceso a owl.AgentWebhook (mig. 028). Las operaciones de administracion siempre filtran por
// propietario; ListForOwnerAsync conserva ademas las suscripciones globales para el dispatcher.
public sealed class AgentWebhookDatabase
{
    private const string WebhookColumns =
        "WebhookId, OwnerUserId, Url, Secret, Events, IsEnabled, CreatedAt, LastAttemptAt, LastStatus, " +
        "LastError";

    private static AgentWebhookData Map(DbDataReader r) => new()
    {
        WebhookId = r.GetString(0),
        OwnerUserId = r.IsDBNull(1) ? null : r.GetString(1),
        Url = r.GetString(2),
        Secret = r.GetString(3),
        Events = r.IsDBNull(4) ? null : r.GetString(4),
        IsEnabled = r.GetBoolean(5),
        CreatedAt = r.GetDateTime(6),
        LastAttemptAt = r.IsDBNull(7) ? null : r.GetDateTime(7),
        LastStatus = r.IsDBNull(8) ? null : r.GetInt32(8),
        LastError = r.IsDBNull(9) ? null : r.GetString(9)
    };

    // Suscripciones que aplican a un propietario: las suyas y las globales.
    public async Task<List<AgentWebhookData>> ListForOwnerAsync(DbConnection conn, string ownerUserId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, $"""
            SELECT {WebhookColumns} FROM owl.AgentWebhook
            WHERE IsEnabled = 1 AND (OwnerUserId IS NULL OR OwnerUserId = @owner)
            ORDER BY WebhookId;
            """, $"""
            SELECT {WebhookColumns} FROM owl.AgentWebhook
            WHERE IsEnabled=TRUE AND (OwnerUserId IS NULL OR OwnerUserId = @owner)
            ORDER BY WebhookId;
            """), conn);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new List<AgentWebhookData>();
        while (await r.ReadAsync(ct)) result.Add(Map(r));
        return result;
    }

    public async Task<List<AgentWebhookData>> ListOwnedAsync(DbConnection conn, string ownerUserId,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand($"""
            SELECT {WebhookColumns} FROM owl.AgentWebhook
            WHERE OwnerUserId = @owner ORDER BY CreatedAt DESC, WebhookId;
            """, conn);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new List<AgentWebhookData>();
        while (await r.ReadAsync(ct)) result.Add(Map(r));
        return result;
    }

    public async Task<AgentWebhookData?> GetOwnedAsync(DbConnection conn, string webhookId,
        string ownerUserId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand($"""
            SELECT {WebhookColumns} FROM owl.AgentWebhook
            WHERE WebhookId = @id AND OwnerUserId = @owner;
            """, conn);
        cmd.Parameters.AddWithValue("@id", webhookId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Map(r) : null;
    }

    public async Task InsertAsync(DbConnection conn, DbTransaction tx, AgentWebhookData data,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            INSERT owl.AgentWebhook (WebhookId, OwnerUserId, Url, Secret, Events, IsEnabled, CreatedAt)
            VALUES (@id, @owner, @url, @secret, @events, @enabled, @created);
            """, """
            INSERT INTO owl.AgentWebhook (WebhookId, OwnerUserId, Url, Secret, Events, IsEnabled, CreatedAt)
            VALUES (@id, @owner, @url, @secret, @events, @enabled, @created);
            """), conn, tx);
        cmd.Parameters.AddWithValue("@id", data.WebhookId);
        cmd.Parameters.AddWithValue("@owner", data.OwnerUserId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@url", data.Url);
        cmd.Parameters.AddWithValue("@secret", data.Secret);
        cmd.Parameters.AddWithValue("@events", (object?)data.Events ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@enabled", data.IsEnabled);
        cmd.Parameters.AddWithValue("@created", data.CreatedAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> UpdateOwnedAsync(DbConnection conn, DbTransaction tx, AgentWebhookData data,
        CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentWebhook
               SET Url = @url, Events = @events, IsEnabled = @enabled, Secret = @secret
             WHERE WebhookId = @id AND OwnerUserId = @owner;
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", data.WebhookId);
        cmd.Parameters.AddWithValue("@owner", data.OwnerUserId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@url", data.Url);
        cmd.Parameters.AddWithValue("@events", (object?)data.Events ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@enabled", data.IsEnabled);
        cmd.Parameters.AddWithValue("@secret", data.Secret);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> DeleteOwnedAsync(DbConnection conn, DbTransaction tx, string webhookId,
        string ownerUserId, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("DELETE FROM owl.AgentWebhook WHERE WebhookId=@id AND OwnerUserId=@owner;", conn, tx);
        cmd.Parameters.AddWithValue("@id", webhookId);
        cmd.Parameters.AddWithValue("@owner", ownerUserId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task RecordAttemptAsync(DbConnection conn, string webhookId, int? status, string? error,
        DateTime attemptedAtUtc, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            UPDATE owl.AgentWebhook
            SET LastAttemptAt = @at, LastStatus = @status, LastError = @error
            WHERE WebhookId = @id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", webhookId);
        cmd.Parameters.AddWithValue("@at", attemptedAtUtc);
        cmd.Parameters.AddWithValue("@status", (object?)status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
