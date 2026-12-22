using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Api.Agents;

// Nombres vigentes OwlAgents; el prototipo OwlAgentsMacos queda como fallback de lectura.
public static class MacLocalCompat
{
    public const string CurrentApplicationName = "OwlAgents";
    public const string LegacyApplicationName = "OwlAgentsMacos";
    public const string ApiKeyFileName = "api-key.txt";

    public static string ApplicationSupportDirectory(string userProfile, string applicationName)
        => Path.Combine(userProfile, "Library", "Application Support", applicationName);

    public static string LegacyDataDirectory(string userProfile)
        => ApplicationSupportDirectory(userProfile, LegacyApplicationName);

    public static string PreferredApiKeyPath(string dataDirectory)
        => Path.Combine(dataDirectory, ApiKeyFileName);

    public static string LegacyApiKeyPath(string userProfile)
        => Path.Combine(LegacyDataDirectory(userProfile), ApiKeyFileName);

    // Ruta vigente si existe; si no, el fichero heredado en su sitio. No copia ni mueve.
    public static string ResolveApiKeyPath(string dataDirectory, string userProfile)
    {
        var preferred = PreferredApiKeyPath(dataDirectory);
        if (File.Exists(preferred)) return preferred;
        var legacy = LegacyApiKeyPath(userProfile);
        if (File.Exists(legacy)) return legacy;
        return preferred;
    }

    // Crea la clave solo en la ruta vigente cuando no hay ninguna. Nunca escribe la heredada.
    public static string EnsureApiKeyFile(string dataDirectory, string userProfile, Func<string>? createKey = null)
    {
        Directory.CreateDirectory(dataDirectory);
        var resolved = ResolveApiKeyPath(dataDirectory, userProfile);
        if (File.Exists(resolved)) return resolved;
        var preferred = PreferredApiKeyPath(dataDirectory);
        var key = createKey?.Invoke() ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(preferred, fileOptions);
        using var writer = new StreamWriter(stream);
        writer.Write(key);
        return preferred;
    }
}

// Mantiene un lease real por conexion: si se pierde, detiene el host antes de aceptar mas trabajo.
public sealed class PostgresLocalHost(IAgentDbConnectionFactory factory, IOptions<AgentRuntimeOptions> options,
    IHostApplicationLifetime lifetime, ILogger<PostgresLocalHost> logger) : BackgroundService
{
    private DbConnection? lease;
    public async Task AcquireLeaseAsync(CancellationToken ct = default)
    {
        if (!options.Value.LocalOnly)
            throw new InvalidOperationException("El lease PostgreSQL requiere el perfil LocalOnly.");
        if (lease is not null) throw new InvalidOperationException("El lease ya esta adquirido.");
        var candidate = await factory.OpenAsync(ct);
        try
        {
            await using var acquire = new AgentDbCommand("SELECT pg_try_advisory_lock(51815181)", candidate);
            if (!Convert.ToBoolean(await acquire.ExecuteScalarAsync(ct)))
                throw new InvalidOperationException("Ya existe un runtime OwlAgents para esta base. Detenlo antes de iniciar otro.");
            lease = candidate;
        }
        catch { await candidate.DisposeAsync(); throw; }
    }

    public async Task BootstrapAsync(CancellationToken ct = default)
    {
        if (lease is null) throw new InvalidOperationException("Adquiere el lease antes del bootstrap.");
        // Verify the same connection is still alive before any bootstrap writes or key-file access.
        await using (var ping = new AgentDbCommand("SELECT 1", lease))
            await ping.ExecuteScalarAsync(ct);
        var directory = AgentRuntimePaths.DataDirectory(options.Value.DataDirectory);
        var path = MacLocalCompat.EnsureApiKeyFile(directory, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(path).Trim()))).ToLowerInvariant();
        await using var conn = await factory.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await new AgentApiClientDatabase().UpsertAsync(conn, tx, "macos-local", "Mac local", "owl", hash, null, 0, ct);
        await using var workspace = new AgentDbCommand("""
            INSERT INTO owl.AgentWorkspace(WorkspaceId,Name,RootPath,AllowedProviders,MaxConcurrentSessions,IsEnabled)
            VALUES('macos-local','Mac local',@root,'pi,codex,claude',0,TRUE) ON CONFLICT(WorkspaceId) DO NOTHING;
            UPDATE owl.AgentWorkspace SET Name='OwlAgents',RootPath=@root WHERE WorkspaceId='macos-local' AND RootPath=@legacyRoot;
            """,conn,tx);
        workspace.Parameters.AddWithValue("@root", Environment.CurrentDirectory);
        workspace.Parameters.AddWithValue("@legacyRoot", Path.Combine(Directory.GetParent(Environment.CurrentDirectory)?.FullName ?? Environment.CurrentDirectory, MacLocalCompat.LegacyApplicationName));
        await workspace.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (lease is null) return;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while(await timer.WaitForNextTickAsync(stoppingToken))
            { await using var ping = new AgentDbCommand("SELECT 1",lease); await ping.ExecuteScalarAsync(stoppingToken); }
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { }
        catch(Exception ex) { logger.LogCritical(ex,"Perdido el lease PostgreSQL del runtime local."); lifetime.StopApplication(); }
    }
    public override void Dispose() { base.Dispose(); lease?.Dispose(); }
}
