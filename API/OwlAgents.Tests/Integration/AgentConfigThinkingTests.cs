using Microsoft.Data.SqlClient;
using OwlAgents.BaseTypes.Entities.Agent;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agent;
using OwlAgents.Database.Datas.Agent;
using Xunit;

namespace OwlAgents.Tests.Integration;

/// <summary>
/// El arranque de sesion sale de una fila de owl.Agent, asi que esa fila tiene que llevar el nivel
/// de thinking con el que arranca y llegar al cliente ya resuelta contra el catalogo de modelos.
/// Guardar un nivel que el modelo no admite crearia una configuracion imposible de arrancar.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class AgentConfigThinkingTests
{
    private readonly IntegrationDatabaseFixture fixture;
    private readonly AgentConfigBusiness business;

    public AgentConfigThinkingTests(IntegrationDatabaseFixture fixture)
    {
        this.fixture = fixture;
        business = new AgentConfigBusiness(fixture.Factory, new AgentConfigDatabase());
        Clean();
    }

    [Fact]
    public async Task AgentConfig_roundtrips_its_default_thinking()
    {
        var llmTypeId = await LlmTypeWithLevelsAsync();

        var created = await business.AddAsync(new AddAgentConfigRq
        {
            LlmTypeID = llmTypeId,
            Name = "con nivel",
            DefaultThinking = " HIGH "
        });

        Assert.Equal("high", created.Data.DefaultThinking);

        await business.UpdateAsync(new UpdateAgentConfigRq
        {
            AgentConfigID = created.Data.AgentConfigID,
            LlmTypeID = llmTypeId,
            Name = "con nivel",
            DefaultThinking = "low"
        });

        var afterUpdate = await GetAsync(created.Data.AgentConfigID);
        Assert.Equal("low", afterUpdate.DefaultThinking);

        // Omitirlo lo borra: es la unica forma de volver al nivel por defecto, y la razon por la que
        // OwlDesktop tiene que reenviarlo en cada guardado.
        await business.UpdateAsync(new UpdateAgentConfigRq
        {
            AgentConfigID = created.Data.AgentConfigID,
            LlmTypeID = llmTypeId,
            Name = "con nivel"
        });

        Assert.Null((await GetAsync(created.Data.AgentConfigID)).DefaultThinking);
    }

    [Fact]
    public async Task AgentConfig_rejects_a_default_thinking_the_model_does_not_allow()
    {
        var llmTypeId = await LlmTypeWithLevelsAsync();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => business.AddAsync(new AddAgentConfigRq
            {
                LlmTypeID = llmTypeId,
                Name = "nivel imposible",
                DefaultThinking = "ultra"
            }));

        Assert.Contains("low, medium, high", exception.Message);
        Assert.Empty((await business.GetAsync(new GetAgentConfigsRq())).Agents);
    }

    [Fact]
    public async Task AgentConfig_search_returns_provider_key_model_id_and_thinking_options()
    {
        var llmTypeId = await LlmTypeWithLevelsAsync();
        await business.AddAsync(new AddAgentConfigRq { LlmTypeID = llmTypeId, Name = "resuelto" });

        var agent = Assert.Single((await business.GetAsync(new GetAgentConfigsRq())).Agents);

        Assert.False(string.IsNullOrWhiteSpace(agent.ProviderKey));
        Assert.False(string.IsNullOrWhiteSpace(agent.ModelId));
        Assert.Equal("low,medium,high", agent.ThinkingOptions);
    }

    // FK_Agent_LlmType impide que una configuracion apunte a un modelo inexistente, que es la otra
    // mitad de la misma garantia: nombrar un agente basta para arrancar porque su modelo existe.
    [Fact]
    public async Task AgentConfig_cannot_point_at_a_model_that_does_not_exist()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => business.AddAsync(new AddAgentConfigRq { LlmTypeID = 900000, Name = "huerfano" }));

        Assert.Contains("900000", exception.Message);
        Assert.Empty((await business.GetAsync(new GetAgentConfigsRq())).Agents);
    }

    private async Task<AgentConfigData> GetAsync(int agentConfigId)
    {
        var agents = (await business.GetAsync(new GetAgentConfigsRq())).Agents;
        return agents.Single(agent => agent.AgentConfigID == agentConfigId);
    }

    /// <summary>Un modelo con niveles conocidos, para no depender de lo que traiga el catalogo.</summary>
    private async Task<int> LlmTypeWithLevelsAsync()
    {
        await using var conn = await fixture.Factory.OpenAsync();
        await using var cmd = new SqlCommand("""
            DECLARE @id INT = (SELECT TOP 1 LlmTypeID FROM owl.LlmType ORDER BY LlmTypeID);
            UPDATE owl.LlmType SET ThinkingOptions = N'low,medium,high' WHERE LlmTypeID = @id;
            SELECT @id;
            """, conn);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    private void Clean()
    {
        using var conn = new SqlConnection(fixture.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand("DELETE FROM owl.AgentPrompt; DELETE FROM owl.Agent;", conn);
        cmd.ExecuteNonQuery();
    }
}
