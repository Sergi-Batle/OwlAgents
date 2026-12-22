using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Text.Json;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Database.Datas.Agents;

public sealed class AgentSessionTodoWrite
{
    public string InternalSessionId { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Source { get; init; } = "";
    public long Version { get; init; }
    public string? SourceEventId { get; init; }
    public IReadOnlyList<AgentTodoItem>? Items { get; init; }
    public bool IsPartial { get; init; }
    public long? ScannedLastSeq { get; init; }
    public DateTime? UpdatedAt { get; init; }
}

public sealed class AgentSessionTodoRow
{
    public string InternalSessionId { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Source { get; init; } = "";
    public long Version { get; init; }
    public string? SourceEventId { get; init; }
    public string? SnapshotJson { get; init; }
    public int Total { get; init; }
    public int Pending { get; init; }
    public int InProgress { get; init; }
    public int Completed { get; init; }
    public string? ActiveText { get; init; }
    public bool IsPartial { get; init; }
    public long? ScannedLastSeq { get; init; }
    public DateTime UpdatedAt { get; init; }

    public AgentTodoSnapshot? ToSnapshot()
    {
        if (string.Equals(Source, "none", StringComparison.OrdinalIgnoreCase)) return null;
        var items = AgentSessionTodoDatabase.DeserializeItems(SnapshotJson);
        if (SnapshotJson is null && items.Count == 0) return null;
        return new AgentTodoSnapshot
        {
            Version = Version,
            Source = Source,
            IsPartial = IsPartial,
            UpdatedAt = UpdatedAt,
            Items = items,
            Summary = new AgentTodoSummary
            {
                Version = Version,
                Total = Total,
                Pending = Pending,
                InProgress = InProgress,
                Completed = Completed,
                ActiveText = InProgress > 0 ? ActiveText : null,
                IsPartial = IsPartial
            }
        };
    }
}

// Una fila por sesion. El upsert no retrocede: una version menor no pisa, salvo el marcador 'none'.
public sealed class AgentSessionTodoDatabase
{
    public const int ActiveTextMax = 200;
    internal const string ReplacePredicate = "@version > target.Version OR target.Source = N'none'";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool ShouldReplace(string? currentSource, long currentVersion, long incomingVersion)
        => string.IsNullOrEmpty(currentSource)
           || string.Equals(currentSource, "none", StringComparison.OrdinalIgnoreCase)
           || incomingVersion > currentVersion;

    public static bool CanWrite(string? internalSessionId, string? provider, string? source)
        => !string.IsNullOrWhiteSpace(internalSessionId)
           && !string.IsNullOrWhiteSpace(provider)
           && source is "live" or "output" or "transcript" or "none";

    public static string SerializeItems(IReadOnlyList<AgentTodoItem>? items)
        => JsonSerializer.Serialize(items ?? [], JsonOptions);

    public static List<AgentTodoItem> DeserializeItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<AgentTodoItem>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static (int Total, int Pending, int InProgress, int Completed, string? ActiveText) Counts(
        IReadOnlyList<AgentTodoItem>? items)
    {
        var pending = 0;
        var inProgress = 0;
        var completed = 0;
        string? active = null;
        if (items is not null)
        {
            foreach (var item in items)
            {
                var status = (item.Status ?? "").Trim().Replace('-', '_').ToLowerInvariant();
                if (status == "pending") pending++;
                else if (status == "in_progress")
                {
                    inProgress++;
                    active ??= string.IsNullOrWhiteSpace(item.ActiveForm) ? item.Subject : item.ActiveForm;
                }
                else if (status == "completed") completed++;
            }
        }
        if (inProgress == 0 || string.IsNullOrWhiteSpace(active)) active = null;
        else
        {
            active = active.Trim();
            if (active.Length > ActiveTextMax) active = active[..ActiveTextMax];
        }
        return (pending + inProgress + completed, pending, inProgress, completed, active);
    }

    public async Task<(long Seq, string? SourceEventId)?> FindFinalSeqAsync(DbConnection conn,
        string internalSessionId, string messageId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(internalSessionId) || string.IsNullOrWhiteSpace(messageId)) return null;
        await using var cmd = new AgentDbCommand(DbDialect.Choose(conn, """
            SELECT TOP 1 Seq, SourceEventId
            FROM owl.AgentSessionOutput
            WHERE InternalSessionId = @id AND MessageId = @messageId AND Phase IN (N'final', N'rewrite')
            ORDER BY Seq DESC;
            """, """
            SELECT Seq, SourceEventId
            FROM owl.AgentSessionOutput
            WHERE InternalSessionId = @id AND MessageId = @messageId AND Phase IN ('final', 'rewrite')
            ORDER BY Seq DESC LIMIT 1;
            """), conn);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        cmd.Parameters.AddWithValue("@messageId", messageId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    public async Task<AgentSessionTodoRow?> GetAsync(DbConnection conn, string internalSessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(internalSessionId)) return null;
        if (!await AgentTodoSchema.IsAvailableAsync(conn, null, ct)) return null;
        await using var cmd = new AgentDbCommand("""
            SELECT Provider, Source, Version, SourceEventId, SnapshotJson,
                   Total, Pending, InProgress, Completed, ActiveText, IsPartial, ScannedLastSeq, UpdatedAt
            FROM owl.AgentSessionTodo
            WHERE InternalSessionId = @id;
            """, conn);
        cmd.Parameters.AddWithValue("@id", internalSessionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new AgentSessionTodoRow
        {
            InternalSessionId = internalSessionId,
            Provider = reader.GetString(0),
            Source = reader.GetString(1),
            Version = reader.GetInt64(2),
            SourceEventId = reader.IsDBNull(3) ? null : reader.GetString(3),
            SnapshotJson = reader.IsDBNull(4) ? null : reader.GetString(4),
            Total = reader.GetInt32(5),
            Pending = reader.GetInt32(6),
            InProgress = reader.GetInt32(7),
            Completed = reader.GetInt32(8),
            ActiveText = reader.IsDBNull(9) ? null : reader.GetString(9),
            IsPartial = reader.GetBoolean(10),
            ScannedLastSeq = reader.IsDBNull(11) ? null : reader.GetInt64(11),
            UpdatedAt = reader.GetDateTime(12)
        };
    }

    public async Task<bool> UpsertAsync(DbConnection conn, AgentSessionTodoWrite write, CancellationToken ct)
    {
        if (!CanWrite(write.InternalSessionId, write.Provider, write.Source)) return false;
        if (!await AgentTodoSchema.IsAvailableAsync(conn, null, ct)) return false;

        return await UpsertTransactionAsync(conn, write, DbDialect.IsPostgres(conn), ct);
    }

    internal static async Task<bool> UpsertTransactionAsync(DbConnection conn, AgentSessionTodoWrite write,
        bool postgres, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            // Lock before reading, including when the row does not exist yet.
            await PostgresLocks.TransactionAsync(conn, tx, "todo:" + write.InternalSessionId, postgres, ct);
            var applied = await UpsertCoreAsync(conn, tx, write, postgres, ct);
            await tx.CommitAsync(ct);
            return applied;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<bool> UpsertCoreAsync(DbConnection conn, DbTransaction tx,
        AgentSessionTodoWrite write, bool postgres, CancellationToken ct)
    {
        string? currentSource = null;
        long currentVersion = 0;
        await using (var read = new AgentDbCommand(postgres ? """
            SELECT Source,Version FROM owl.AgentSessionTodo WHERE InternalSessionId=@id FOR UPDATE;
            """ : """
            SELECT Source, Version
            FROM owl.AgentSessionTodo WITH (UPDLOCK, HOLDLOCK)
            WHERE InternalSessionId = @id;
            """, conn, tx))
        {
            read.Parameters.AddWithValue("@id", write.InternalSessionId);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                currentSource = reader.GetString(0);
                currentVersion = reader.GetInt64(1);
            }
        }

        if (currentSource is not null && !ShouldReplace(currentSource, currentVersion, write.Version))
            return false;

        var counts = Counts(write.Items);
        var json = string.Equals(write.Source, "none", StringComparison.OrdinalIgnoreCase)
            ? null
            : SerializeItems(write.Items);
        var updatedAt = write.UpdatedAt ?? DateTime.UtcNow;

        await using var cmd = new AgentDbCommand(postgres ? PostgresUpsertSql : $"""
            MERGE owl.AgentSessionTodo AS target
            USING (SELECT @id AS InternalSessionId) AS src
               ON target.InternalSessionId = src.InternalSessionId
            WHEN MATCHED AND ({ReplacePredicate}) THEN
                UPDATE SET Provider = @provider, Source = @source, Version = @version,
                           SourceEventId = @eventId, SnapshotJson = @json,
                           Total = @total, Pending = @pending, InProgress = @inProgress, Completed = @completed,
                           ActiveText = @active, IsPartial = @partial, ScannedLastSeq = @scanned, UpdatedAt = @updated
            WHEN NOT MATCHED THEN
                INSERT (InternalSessionId, Provider, Source, Version, SourceEventId, SnapshotJson,
                        Total, Pending, InProgress, Completed, ActiveText, IsPartial, ScannedLastSeq, UpdatedAt)
                VALUES (@id, @provider, @source, @version, @eventId, @json,
                        @total, @pending, @inProgress, @completed, @active, @partial, @scanned, @updated);
            """, conn, tx);
        cmd.Parameters.AddWithValue("@id", write.InternalSessionId);
        cmd.Parameters.AddWithValue("@provider", write.Provider);
        cmd.Parameters.AddWithValue("@source", write.Source);
        cmd.Parameters.AddWithValue("@version", write.Version);
        cmd.Parameters.AddWithValue("@eventId", (object?)write.SourceEventId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@json", (object?)json ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@total", counts.Total);
        cmd.Parameters.AddWithValue("@pending", counts.Pending);
        cmd.Parameters.AddWithValue("@inProgress", counts.InProgress);
        cmd.Parameters.AddWithValue("@completed", counts.Completed);
        cmd.Parameters.AddWithValue("@active", (object?)counts.ActiveText ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@partial", write.IsPartial);
        cmd.Parameters.AddWithValue("@scanned", (object?)write.ScannedLastSeq ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updated", updatedAt);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    internal const string PostgresUpsertSql = """
        INSERT INTO owl.AgentSessionTodo(InternalSessionId,Provider,Source,Version,SourceEventId,SnapshotJson,Total,Pending,InProgress,Completed,ActiveText,IsPartial,ScannedLastSeq,UpdatedAt)
        VALUES(@id,@provider,@source,@version,@eventId,@json,@total,@pending,@inProgress,@completed,@active,@partial,@scanned,@updated)
        ON CONFLICT(InternalSessionId) DO UPDATE SET Provider=EXCLUDED.Provider,Source=EXCLUDED.Source,Version=EXCLUDED.Version,SourceEventId=EXCLUDED.SourceEventId,SnapshotJson=EXCLUDED.SnapshotJson,Total=EXCLUDED.Total,Pending=EXCLUDED.Pending,InProgress=EXCLUDED.InProgress,Completed=EXCLUDED.Completed,ActiveText=EXCLUDED.ActiveText,IsPartial=EXCLUDED.IsPartial,ScannedLastSeq=EXCLUDED.ScannedLastSeq,UpdatedAt=EXCLUDED.UpdatedAt
        WHERE EXCLUDED.Version > AgentSessionTodo.Version OR AgentSessionTodo.Source = 'none';
        """;
}
