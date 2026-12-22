using OwlAgents.BaseTypes.Options;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Api.Agents;

internal static class AgentHostProfile
{
    internal static bool Configure(ConfigurationManager configuration, bool postgresSwitch, Action loadPostgresConfiguration)
    {
        var postgres = postgresSwitch || AgentDatabaseProvider.IsPostgres(configuration["Database:Provider"]);
        if (!postgres) return false; // Preserve the existing SQL Server defaults.

        loadPostgresConfiguration();
        // Both selectors describe the SAME local profile. Later configuration cannot reopen the bridge
        // or anonymous access, nor select SQL Server after loading PostgreSQL defaults.
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "PostgreSql",
            ["Agents:LocalOnly"] = "true",
            ["Agents:LocalRuntimeEnabled"] = "true",
            ["Agents:LocalMachineId"] = "macos-local",
            ["Agents:RequireApiKey"] = "true",
            ["Agents:AllowAnonymousLoopback"] = "false"
        });
        return true;
    }

    internal static bool ValidateLocalOptions(AgentRuntimeOptions options)
        => options.LocalOnly && options.LocalRuntimeEnabled && options.RequireApiKey &&
           !options.AllowAnonymousLoopback && options.LocalMachineId == "macos-local";

}

internal static class PostgresStartup
{
    // The lease protects schema changes as well as the runtime, including migrate-only invocations.
    internal static async Task InitializeAsync(Func<CancellationToken, Task> acquireLease,
        Func<CancellationToken, Task> migrate, Func<CancellationToken, Task> bootstrap,
        bool migrateOnly, CancellationToken ct = default)
    {
        await acquireLease(ct);
        await migrate(ct);
        if (!migrateOnly) await bootstrap(ct);
    }
}
