using System.Data.Common;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Database.Datas.Agents;

// Detecta si la mig. 118 (owl.AgentsGroup + columnas de grupo en owl.AgentSession) esta aplicada.
// La API puede publicarse antes que la migracion: sin esta deteccion, cada SELECT de sesiones
// pediria columnas inexistentes y caeria TODO el servidor de agentes. Con ella las sesiones se leen
// igual (grupo/padre/rol a NULL) y solo las operaciones de grupo fallan con GROUPS_UNAVAILABLE.
//
// Cacheado por proceso. Presente no cambia; ausente se vuelve a comprobar cada minuto, para que
// aplicar la migracion con la API en marcha se recoja sin reiniciarla.
public static class AgentGroupSchema
{
    private const int Unknown = 0, Present = 1, Missing = 2;
    private static readonly TimeSpan MissingRecheck = TimeSpan.FromMinutes(1);

    private static int _state = Unknown;
    private static long _checkedAtTicks;

    public static async Task<bool> IsAvailableAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        if (DbDialect.IsPostgres(conn))
        {
            await using var postgres = new AgentDbCommand("SELECT CASE WHEN to_regclass('owl.agentsgroup') IS NULL THEN 0 ELSE 1 END",conn,tx);
            return Convert.ToInt32(await postgres.ExecuteScalarAsync(ct))==1;
        }

        var state = Volatile.Read(ref _state);
        if (state == Present) return true;
        if (state == Missing &&
            DateTime.UtcNow.Ticks - Interlocked.Read(ref _checkedAtTicks) < MissingRecheck.Ticks)
            return false;

        await using var cmd = new AgentDbCommand("""
            SELECT CASE WHEN OBJECT_ID(N'owl.AgentsGroup', N'U') IS NOT NULL
                          AND COL_LENGTH(N'owl.AgentSession', N'AgentsGroupID') IS NOT NULL
                          AND COL_LENGTH(N'owl.AgentSession', N'ParentInternalSessionId') IS NOT NULL
                          AND COL_LENGTH(N'owl.AgentSession', N'AgentRole') IS NOT NULL
                          AND COL_LENGTH(N'owl.AgentSession', N'AgentCapabilities') IS NOT NULL
                        THEN 1 ELSE 0 END;
            """, conn, tx);
        var available = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        Interlocked.Exchange(ref _checkedAtTicks, DateTime.UtcNow.Ticks);
        Volatile.Write(ref _state, available ? Present : Missing);
        return available;
    }

    // Solo tests: olvida la deteccion para forzar otra consulta.
    public static void Reset()
    {
        Volatile.Write(ref _state, Unknown);
        Interlocked.Exchange(ref _checkedAtTicks, 0);
    }
}
