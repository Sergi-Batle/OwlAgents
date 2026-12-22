using System.Data.Common;

namespace OwlAgents.Database.Infrastructure;

public static class PostgresLocks
{
    public static Task TransactionAsync(DbConnection connection, DbTransaction? transaction, string resource, CancellationToken ct)
        => TransactionAsync(connection, transaction, resource, DbDialect.IsPostgres(connection), ct);

    internal static async Task TransactionAsync(DbConnection connection, DbTransaction? transaction, string resource, bool postgres, CancellationToken ct)
    {
        if (!postgres || transaction is null) return;
        await using var command = new AgentDbCommand("SELECT pg_advisory_xact_lock(hashtextextended(@resource,5181))",connection,transaction);
        command.Parameters.AddWithValue("@resource",resource);
        await command.ExecuteNonQueryAsync(ct);
    }
}
