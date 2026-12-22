using System.Data.Common;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Database.Datas.Agents;

// Detecta si la mig. 119 (owl.AgentSessionTodo) esta aplicada. La API puede publicarse antes:
// sin la tabla el repositorio no escribe y la lectura devuelve null, sin tumbar el listado.
public static class AgentTodoSchema
{
    private const int Unknown = 0, Present = 1, Missing = 2;
    private static readonly TimeSpan MissingRecheck = TimeSpan.FromMinutes(1);

    private static int _state = Unknown;
    private static long _checkedAtTicks;

    public static async Task<bool> IsAvailableAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        if (DbDialect.IsPostgres(conn))
        {
            await using var postgres = new AgentDbCommand("SELECT CASE WHEN to_regclass('owl.agentsessiontodo') IS NULL THEN 0 ELSE 1 END",conn,tx);
            return Convert.ToInt32(await postgres.ExecuteScalarAsync(ct))==1;
        }

        var state = Volatile.Read(ref _state);
        if (state == Present) return true;
        if (state == Missing &&
            DateTime.UtcNow.Ticks - Interlocked.Read(ref _checkedAtTicks) < MissingRecheck.Ticks)
            return false;

        await using var cmd = new AgentDbCommand("""
            SELECT CASE WHEN OBJECT_ID(N'owl.AgentSessionTodo', N'U') IS NOT NULL THEN 1 ELSE 0 END;
            """, conn, tx);
        var available = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        Interlocked.Exchange(ref _checkedAtTicks, DateTime.UtcNow.Ticks);
        Volatile.Write(ref _state, available ? Present : Missing);
        return available;
    }

    public static void Reset()
    {
        Volatile.Write(ref _state, Unknown);
        Interlocked.Exchange(ref _checkedAtTicks, 0);
    }
}
