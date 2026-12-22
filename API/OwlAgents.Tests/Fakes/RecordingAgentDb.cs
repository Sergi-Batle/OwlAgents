using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Tests.Fakes;

// Offline ADO.NET recorder. Never opens a socket or resolves real configuration.
internal sealed class RecordingAgentDb : DbConnection, IAgentDbConnectionFactory
{
    public readonly List<Command> Commands = [];
    public Func<Command, Task<object?>> Scalar = _ => Task.FromResult<object?>(0);
    public Func<Command, Task<int>> NonQuery = _ => Task.FromResult(1);
    public Func<Command, DbDataReader> Reader = _ => new DataTable().CreateDataReader();
    public Action<Transaction>? RolledBack { get; init; }
    public bool IsDisposed { get; private set; }
    public int OpenCount { get; private set; }
    [System.Diagnostics.CodeAnalysis.AllowNull] public override string ConnectionString { get; set; } = "";
    public override string Database => "offline";
    public override string DataSource => "offline";
    public override string ServerVersion => "offline";
    public override ConnectionState State => ConnectionState.Open;
    Task<DbConnection> IAgentDbConnectionFactory.OpenAsync(CancellationToken ct) { OpenCount++; return Task.FromResult<DbConnection>(this); }
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    public override void Close() { }
    public override void Open() { }
    protected override void Dispose(bool disposing) { IsDisposed = true; base.Dispose(disposing); }
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new Transaction(this);
    protected override DbCommand CreateDbCommand()
    {
        var command = new Command(this);
        Commands.Add(command);
        return command;
    }
    internal sealed class Transaction(RecordingAgentDb db) : DbTransaction
    {
        public readonly List<Action> OnRelease = [];
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => db;
        public override void Commit() => Release();
        public override void Rollback() { db.RolledBack?.Invoke(this); Release(); }
        private void Release() { foreach (var release in OnRelease) release(); OnRelease.Clear(); }
        protected override void Dispose(bool disposing) { Release(); base.Dispose(disposing); }
    }
    internal sealed class Command(RecordingAgentDb db) : DbCommand
    {
        private readonly SqlCommand parameters = new();
        [System.Diagnostics.CodeAnalysis.AllowNull] public override string CommandText { get; set; } = "";
        public object? Value(string name) => Parameters[name].Value;
        public new Transaction? Transaction => (Transaction?)DbTransaction;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = db;
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => parameters.Parameters;
        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SqlParameter();
        public override int ExecuteNonQuery() => db.NonQuery(this).GetAwaiter().GetResult();
        public override object? ExecuteScalar() => db.Scalar(this).GetAwaiter().GetResult();
        public override Task<int> ExecuteNonQueryAsync(CancellationToken ct) => db.NonQuery(this);
        public override Task<object?> ExecuteScalarAsync(CancellationToken ct) => db.Scalar(this);
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => db.Reader(this);
    }

    public static DbDataReader Rows(string[] columns, params object[][] rows)
    {
        var table = new DataTable();
        for (var i = 0; i < columns.Length; i++) table.Columns.Add(columns[i], rows.Length > 0 ? rows[0][i].GetType() : typeof(object));
        foreach (var row in rows) table.Rows.Add(row);
        return table.CreateDataReader();
    }
}
