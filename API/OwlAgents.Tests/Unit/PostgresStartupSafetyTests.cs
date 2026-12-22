using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Database.Infrastructure;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PostgresStartupSafetyTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "PostgreSql")]
    [InlineData(false, "postgresql")]
    [InlineData(false, "Postgres")]
    public void BothSelectorsEnforceIdenticalSecureProfile(bool flag, string? provider)
    {
        var config = new ConfigurationManager();
        config["Database:Provider"] = provider;
        var loaded = false;
        Assert.True(AgentHostProfile.Configure(config, flag, () =>
        {
            loaded = true;
            config["Database:Provider"] = "SqlServer";
            config["Agents:LocalOnly"] = "false";
            config["Agents:RequireApiKey"] = "false";
            config["Agents:AllowAnonymousLoopback"] = "true";
            config["Agents:LocalRuntimeEnabled"] = "false";
            config["Agents:LocalMachineId"] = "remote";
        }));
        Assert.True(loaded);
        Assert.True(AgentDatabaseProvider.IsPostgres(config["Database:Provider"]));
        Assert.True(AgentHostProfile.ValidateLocalOptions(config.GetSection("Agents").Get<AgentRuntimeOptions>()!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SqlServer")]
    public void SqlServerDefaultIsUnchanged(string? provider)
    {
        var config = new ConfigurationManager();
        config["Database:Provider"] = provider;
        config["Agents:LocalOnly"] = "false";
        Assert.False(AgentHostProfile.Configure(config, false, () => throw new Exception("Must not load profile")));
        Assert.Equal(provider, config["Database:Provider"]);
        Assert.Equal("false", config["Agents:LocalOnly"]);
    }

    [Fact]
    public void UnsafeOptionsFailValidation()
    {
        Assert.False(AgentHostProfile.ValidateLocalOptions(new AgentRuntimeOptions()));
        Assert.False(AgentHostProfile.ValidateLocalOptions(new AgentRuntimeOptions
        { LocalOnly = true, RequireApiKey = true, LocalRuntimeEnabled = true, LocalMachineId = "remote" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyLeaseNeverMigratesOrBootstrapsAndClosesConnection(bool migrateOnly)
    {
        var db = new RecordingAgentDb { Scalar = _ => Task.FromResult<object?>(false) };
        using var host = Host(db);
        var migrations = 0;
        var bootstraps = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresStartup.InitializeAsync(
            host.AcquireLeaseAsync, _ => { migrations++; return Task.CompletedTask; },
            _ => { bootstraps++; return Task.CompletedTask; }, migrateOnly));
        Assert.Equal(0, migrations);
        Assert.Equal(0, bootstraps);
        Assert.True(db.IsDisposed);
        Assert.Single(db.Commands);
        Assert.Contains("pg_try_advisory_lock", db.Commands[0].CommandText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeasePrecedesMigrationAndBootstrapIsRuntimeOnly(bool migrateOnly)
    {
        var events = new List<string>();
        var db = new RecordingAgentDb { Scalar = _ => { events.Add("lease"); return Task.FromResult<object?>(true); } };
        using (var host = Host(db))
        {
            await PostgresStartup.InitializeAsync(host.AcquireLeaseAsync,
                _ => { Assert.False(db.IsDisposed); events.Add("migrate"); return Task.CompletedTask; },
                _ => { events.Add("bootstrap"); return Task.CompletedTask; }, migrateOnly);
            Assert.Equal(migrateOnly ? ["lease", "migrate"] : new[] { "lease", "migrate", "bootstrap" }, events);
        }
        Assert.True(db.IsDisposed);
    }

    [Fact]
    public async Task BootstrapWithoutLeaseDoesNotOpenDbOrAccessFiles()
    {
        var db = new RecordingAgentDb();
        using var host = Host(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.BootstrapAsync());
        Assert.Equal(0, db.OpenCount);
    }

    [Fact]
    public async Task MigrationFailureDoesNotBootstrapAndLeaseIsReleasedOnDisposal()
    {
        var db = new RecordingAgentDb { Scalar = _ => Task.FromResult<object?>(true) };
        using (var host = Host(db))
            await Assert.ThrowsAsync<NotSupportedException>(() => PostgresStartup.InitializeAsync(
                host.AcquireLeaseAsync, _ => throw new NotSupportedException(),
                _ => throw new Exception("Must not bootstrap"), false));
        Assert.True(db.IsDisposed);
    }

    private static PostgresLocalHost Host(RecordingAgentDb db) => new(db,
        Options.Create(new AgentRuntimeOptions { LocalOnly = true }), new Lifetime(), NullLogger<PostgresLocalHost>.Instance);
    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() { }
    }
}
