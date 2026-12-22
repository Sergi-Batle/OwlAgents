using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Lookups;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Integration;

// "Obtener de los CLI" (POST /api/v1/agents/llmtypes/sync) deja owl.LlmType como espejo del CLI:
// inserta los nuevos, mantiene los que siguen llegando y borra los que ya no vienen. Los tests usan
// un proveedor propio ('testcli') para no tocar el catalogo sembrado por Schema.sql.
[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class LlmTypeSyncTests
{
    private const string ProviderKey = "testcli";
    private const string OtherProviderKey = "testcli2";
    private static readonly (string Key, string Name)[] TestProviders =
        [(ProviderKey, "Test CLI"), (OtherProviderKey, "Test CLI 2")];

    private readonly IntegrationDatabaseFixture _fx;
    private readonly AgentSessionBusiness _business;

    public LlmTypeSyncTests(IntegrationDatabaseFixture fx)
    {
        _fx = fx;
        _business = new AgentSessionBusiness(
            fx.Factory, new MachineDatabase(), new AgentSessionDatabase(), new AgentSessionAuxDatabase(),
            new AgentWorkspaceDatabase(), new AgentApiClientDatabase(), new LookupDatabase(), new NoopSender(),
            new FakeLocalAgentRuntime("TEST-MACHINE"),
            FakeAgentProvider.BuildDefaultRegistry(), new SingleUserAgentCallerContext(), [],
            Options.Create(new AgentRuntimeOptions()), NullLogger<AgentSessionBusiness>.Instance);
        ResetTestProvider();
    }

    [Fact]
    public async Task Sync_ModelNoLongerReturned_IsDeleted()
    {
        await SyncAsync(("model-a", "A"), ("model-b", "B"));

        var rs = await SyncAsync(("model-a", "A"));

        Assert.Equal(0, rs.Inserted);
        Assert.Equal(1, rs.Updated);
        Assert.Equal(1, rs.Deleted);
        Assert.Equal(0, rs.KeptInUse);
        Assert.Equal(["model-a"], await ListModelIdsAsync());
    }

    [Fact]
    public async Task Sync_NewModel_IsInsertedAndExistingKept()
    {
        await SyncAsync(("model-a", "A"));

        var rs = await SyncAsync(("model-a", "A"), ("model-c", "C"));

        Assert.Equal(1, rs.Inserted);
        Assert.Equal(1, rs.Updated);
        Assert.Equal(0, rs.Deleted);
        Assert.Equal(["model-a", "model-c"], await ListModelIdsAsync());
    }

    [Fact]
    public async Task Sync_ModelInUse_IsKeptInsteadOfDeleted()
    {
        await SyncAsync(("model-a", "A"), ("model-b", "B"));
        await ReferenceModelFromAgentAsync("model-b");

        var rs = await SyncAsync(("model-a", "A"));

        Assert.Equal(0, rs.Deleted);
        Assert.Equal(1, rs.KeptInUse);
        Assert.Equal(["model-a", "model-b"], await ListModelIdsAsync());
    }

    // Un CLI que falla no devuelve modelos: su catalogo no se puede comparar, asi que no se toca.
    [Fact]
    public async Task Sync_ProviderWithoutModels_IsNotTouched()
    {
        await SyncAsync(("model-a", "A"), ("model-b", "B"));
        await SyncAsync(OtherProviderKey, ("otro-1", "Otro 1"), ("otro-2", "Otro 2"));

        // Solo responde el primer proveedor: el otro se queda como estaba, no vaciado.
        var rs = await SyncAsync(("model-a", "A"));

        Assert.Equal(1, rs.Deleted);
        Assert.Equal(["model-a"], await ListModelIdsAsync());
        Assert.Equal(["otro-1", "otro-2"], await ListModelIdsAsync(OtherProviderKey));
    }

    // El CLI cambia el ModelId de un modelo pero conserva su nombre: la fila vieja ocupa el nombre
    // (UQ_LlmType_Provider_Name) y el alta reventaba con 500 antes de que el barrido la borrase.
    [Fact]
    public async Task Sync_ModelIdRenamed_KeepsNameWithoutUniqueViolation()
    {
        await SyncAsync(("model-a", "A"));

        var rs = await SyncAsync(("model-a-1", "A"));

        Assert.Equal(1, rs.Inserted);
        Assert.Equal(1, rs.Deleted);
        Assert.Equal(["model-a-1"], await ListModelIdsAsync());
        Assert.Equal(["A"], await ListNamesAsync());
    }

    // Misma colision con la fila vieja EN USO: no se puede borrar, asi que se queda con el nombre
    // desambiguado por su ModelId y el modelo nuevo conserva el nombre limpio del CLI.
    [Fact]
    public async Task Sync_ModelIdRenamed_WhileOldInUse_DisambiguatesOldName()
    {
        await SyncAsync(("model-a", "A"));
        await ReferenceModelFromAgentAsync("model-a");

        var rs = await SyncAsync(("model-a-1", "A"));

        Assert.Equal(1, rs.Inserted);
        Assert.Equal(0, rs.Deleted);
        Assert.Equal(1, rs.KeptInUse);
        Assert.Equal(["model-a", "model-a-1"], await ListModelIdsAsync());
        Assert.Equal(["A", "A (model-a)"], await ListNamesAsync());
    }

    [Fact]
    public async Task Sync_UnknownProvider_IsReportedAndNotCreated()
    {
        var rs = await _business.SyncLlmTypesAsync(new SyncLlmTypesRq
        {
            Models = [new SyncLlmTypeItem { ProviderKey = "no-existe", ModelId = "x", Name = "X" }]
        });

        Assert.Contains("no-existe", rs.UnknownProviders);
        Assert.Equal(0, rs.Inserted);
        Assert.Equal(0, rs.Deleted);
    }

    private Task<SyncLlmTypesRs> SyncAsync(params (string ModelId, string Name)[] models)
        => SyncAsync(ProviderKey, models);

    private Task<SyncLlmTypesRs> SyncAsync(string providerKey, params (string ModelId, string Name)[] models)
        => _business.SyncLlmTypesAsync(new SyncLlmTypesRq
        {
            Models = models
                .Select(model => new SyncLlmTypeItem
                {
                    ProviderKey = providerKey,
                    ModelId = model.ModelId,
                    Name = model.Name
                })
                .ToList()
        });

    private async Task<List<string>> ListModelIdsAsync(string providerKey = ProviderKey)
    {
        await using var conn = await _fx.Factory.OpenAsync();
        await using var cmd = new SqlCommand("""
            SELECT l.ModelId
              FROM owl.LlmType l
              JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
             WHERE p.ProviderKey = @key
             ORDER BY l.ModelId;
            """, conn);
        cmd.Parameters.AddWithValue("@key", providerKey);
        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list;
    }

    private async Task<List<string>> ListNamesAsync(string providerKey = ProviderKey)
    {
        await using var conn = await _fx.Factory.OpenAsync();
        await using var cmd = new SqlCommand("""
            SELECT l.Name
              FROM owl.LlmType l
              JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
             WHERE p.ProviderKey = @key
             ORDER BY l.Name;
            """, conn);
        cmd.Parameters.AddWithValue("@key", providerKey);
        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list;
    }

    // owl.Agent tiene FK NOT NULL a owl.LlmType: una configuracion que apunta al modelo impide su borrado.
    private async Task ReferenceModelFromAgentAsync(string modelId)
    {
        await using var conn = await _fx.Factory.OpenAsync();
        await using var cmd = new SqlCommand("""
            INSERT INTO owl.Agent (LlmTypeID, Name)
            SELECT l.LlmTypeID, N'Agente que usa el modelo'
              FROM owl.LlmType l
              JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
             WHERE p.ProviderKey = @key AND l.ModelId = @modelId;
            """, conn);
        cmd.Parameters.AddWithValue("@key", ProviderKey);
        cmd.Parameters.AddWithValue("@modelId", modelId);
        await cmd.ExecuteNonQueryAsync();
    }

    private void ResetTestProvider()
    {
        using var conn = new SqlConnection(_fx.ConnectionString);
        conn.Open();
        foreach (var (key, name) in TestProviders)
            ResetProvider(conn, key, name);
    }

    private static void ResetProvider(SqlConnection conn, string providerKey, string providerName)
    {
        using var cmd = new SqlCommand("""
            DELETE a
              FROM owl.Agent a
              JOIN owl.LlmType l ON l.LlmTypeID = a.LlmTypeID
              JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
             WHERE p.ProviderKey = @key;

            DELETE l
              FROM owl.LlmType l
              JOIN owl.AgentProviderType p ON p.AgentProviderTypeID = l.AgentProviderTypeID
             WHERE p.ProviderKey = @key;

            DELETE FROM owl.AgentProviderType WHERE ProviderKey = @key;

            INSERT INTO owl.AgentProviderType (Name, ProviderKey) VALUES (@name, @key);
            """, conn);
        cmd.Parameters.AddWithValue("@key", providerKey);
        cmd.Parameters.AddWithValue("@name", providerName);
        cmd.ExecuteNonQuery();
    }

    private sealed class NoopSender : IAgentCommandSender
    {
        public bool IsMachineOnline(string machineId) => true;
        public Task SendStartAsync(string machineId, StartSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendMessageAsync(string machineId, SendMessageCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendStopAsync(string machineId, StopSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendCompactAsync(string machineId, CompactSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
    }
}
