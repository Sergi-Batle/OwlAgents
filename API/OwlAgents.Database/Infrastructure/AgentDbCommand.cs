using System.Data;
using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace OwlAgents.Database.Infrastructure;

// Comando ADO.NET comun. Los dialectos SQL se eligen explicitamente en cada consulta;
// esta clase no traduce SQL ni sustituye semantica de transacciones.
public sealed class AgentDbCommand : IDisposable, IAsyncDisposable
{
    private readonly DbCommand _command;
    public AgentDbCommand(string sql, DbConnection connection, DbTransaction? transaction = null, string? postgresSql = null)
    {
        _command = connection.CreateCommand();
        _command.CommandText = DbDialect.IsPostgres(connection) ? postgresSql ?? sql : sql;
        _command.Transaction = transaction;
        Parameters = new(_command);
    }
    public AgentDbParameters Parameters { get; }
    public int CommandTimeout { get => _command.CommandTimeout; set => _command.CommandTimeout = value; }
    public string CommandText { get => _command.CommandText; set => _command.CommandText = value; }
    public Task<int> ExecuteNonQueryAsync(CancellationToken ct = default) => _command.ExecuteNonQueryAsync(ct);
    public Task<object?> ExecuteScalarAsync(CancellationToken ct = default) => _command.ExecuteScalarAsync(ct);
    public Task<DbDataReader> ExecuteReaderAsync(CancellationToken ct = default) => _command.ExecuteReaderAsync(ct);
    public void Dispose() => _command.Dispose();
    public ValueTask DisposeAsync() => _command.DisposeAsync();
}

public sealed class AgentDbParameters(DbCommand command)
{
    public DbParameter Add(string name, SqlDbType type, int size = 0)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Size = size;
        parameter.DbType = type switch
        {
            SqlDbType.NVarChar or SqlDbType.VarChar => DbType.String,
            SqlDbType.Int => DbType.Int32, SqlDbType.BigInt => DbType.Int64,
            SqlDbType.Bit => DbType.Boolean, SqlDbType.VarBinary => DbType.Binary,
            SqlDbType.DateTime2 => DbType.DateTime2,
            _ => throw new NotSupportedException($"Tipo de parametro no admitido: {type}")
        };
        if (parameter is NpgsqlParameter pg && type == SqlDbType.DateTime2) pg.NpgsqlDbType = NpgsqlDbType.TimestampTz;
        command.Parameters.Add(parameter);
        return parameter;
    }
    public DbParameter AddWithValue(string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (parameter is NpgsqlParameter pg)
        {
            if (value is null or DBNull) pg.NpgsqlDbType = NpgsqlDbType.Unknown;
            else if (value is DateTime timestamp)
            {
                // Los DateTime del contrato siempre representan UTC, tambien los leidos de datetime2.
                pg.NpgsqlDbType = NpgsqlDbType.TimestampTz;
                pg.Value = timestamp.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc) : timestamp.ToUniversalTime();
            }
        }
        command.Parameters.Add(parameter);
        return parameter;
    }
}

public static class DbDialect
{
    public static bool IsPostgres(DbConnection connection) => connection is NpgsqlConnection;
    public static string Choose(DbConnection connection, string sqlServer, string postgres)
        => IsPostgres(connection) ? postgres : sqlServer;
}
