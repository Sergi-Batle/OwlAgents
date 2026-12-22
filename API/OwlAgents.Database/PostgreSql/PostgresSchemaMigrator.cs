using System.Data.Common;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Database.PostgreSql;

public sealed class PostgresSchemaMigrator(IAgentDbConnectionFactory factory)
{
    public async Task ApplyAsync(CancellationToken ct = default)
    {
        await using var connection = await factory.OpenAsync(ct);
        if (!DbDialect.IsPostgres(connection)) return;
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var bootstrap = new AgentDbCommand("""
            SELECT pg_advisory_xact_lock(51810013);
            CREATE SCHEMA IF NOT EXISTS owl;
            CREATE TABLE IF NOT EXISTS owl.SchemaMigration(Version integer PRIMARY KEY, AppliedAt timestamptz NOT NULL DEFAULT now());
            """, connection, transaction)) await bootstrap.ExecuteNonQueryAsync(ct);
        var assembly = typeof(PostgresSchemaMigrator).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n=>n.Contains(".PostgreSql.Migrations.",StringComparison.Ordinal)).Order())
        {
            var version = int.Parse(name.Split('.')[^2].Split('_')[0]);
            await using var exists = new AgentDbCommand("SELECT count(*) FROM owl.SchemaMigration WHERE Version=@version",connection,transaction);
            exists.Parameters.AddWithValue("@version",version);
            if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct)) > 0) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await using var migrate = new AgentDbCommand(await reader.ReadToEndAsync(ct),connection,transaction);
            await migrate.ExecuteNonQueryAsync(ct);
            await using var mark = new AgentDbCommand("INSERT INTO owl.SchemaMigration(Version) VALUES(@version)",connection,transaction);
            mark.Parameters.AddWithValue("@version",version);
            await mark.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }
}
