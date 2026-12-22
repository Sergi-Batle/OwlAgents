using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace OwlAgents.Database.Infrastructure;

public static class AgentDatabaseProvider
{
    public static bool IsPostgres(string? provider)
        => string.Equals(provider, "PostgreSql", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(provider, "Postgres", StringComparison.OrdinalIgnoreCase);
}

public interface IAgentDbConnectionFactory
{
    Task<DbConnection> OpenAsync(CancellationToken ct = default);
}

public sealed class AgentDbConnectionFactory : IAgentDbConnectionFactory, IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly NpgsqlDataSource? _postgres;

    public AgentDbConnectionFactory(IConfiguration configuration)
    {
        var provider = configuration["Database:Provider"] ?? "SqlServer";
        if (AgentDatabaseProvider.IsPostgres(provider))
        {
            _connectionString = configuration.GetConnectionString("OwlAgents")
                ?? throw new InvalidOperationException("PostgreSQL requiere ConnectionStrings:OwlAgents.");
            if (string.IsNullOrWhiteSpace(_connectionString)) throw new InvalidOperationException("La conexion PostgreSQL de OwlAgents esta vacia.");
            _postgres = NpgsqlDataSource.Create(_connectionString);
        }
        else if (provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
            _connectionString = configuration.GetConnectionString("OwlAgents")
                ?? throw new InvalidOperationException("SQL Server requiere ConnectionStrings:OwlAgents.");
        else throw new InvalidOperationException($"Proveedor de base de datos no admitido: {provider}.");
    }

    public async Task<DbConnection> OpenAsync(CancellationToken ct = default)
    {
        if (_postgres is not null) return await _postgres.OpenConnectionAsync(ct);
        var connection = new SqlConnection(_connectionString);
        try { await connection.OpenAsync(ct); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    public ValueTask DisposeAsync() => _postgres?.DisposeAsync() ?? ValueTask.CompletedTask;
}
