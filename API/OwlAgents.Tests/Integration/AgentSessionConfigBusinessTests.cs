using Microsoft.Data.SqlClient;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agent;
using OwlAgents.Database.Datas.Agent;
using Xunit;

namespace OwlAgents.Tests.Integration;

// Presets de arranque de sesion (owl.AgentSessionConfig, mig. 111). Lo que de verdad hay que cubrir
// aqui es el TicketStatusID: no lleva FK, asi que si Business no lo valida, la fila entra con un
// estado inventado y nadie se entera hasta que el cliente pinta un preset sin estado.
[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class AgentSessionConfigBusinessTests
{
    private readonly IntegrationDatabaseFixture fixture;
    private readonly AgentSessionConfigBusiness business;

    public AgentSessionConfigBusinessTests(IntegrationDatabaseFixture fixture)
    {
        this.fixture = fixture;
        business = new AgentSessionConfigBusiness(
            fixture.Factory, new AgentSessionConfigDatabase(), new AgentConfigDatabase());
        Clean();
    }

    [Fact]
    public async Task Create_list_update_and_delete_session_config()
    {
        var (agentId, promptId) = await SeedAsync();
        var ticketStatusId = await FirstTicketStatusIdAsync();

        var created = await business.AddAsync(new AddAgentSessionConfigRq
        {
            Name = "  Plan con claude  ",
            AgentID = agentId,
            PromptID = promptId,
            TicketStatusID = ticketStatusId
        });

        Assert.Equal("Plan con claude", created.Data.Name);
        Assert.Equal(agentId, created.Data.AgentID);
        Assert.Equal("Agente de prueba", created.Data.AgentName);
        Assert.Equal(promptId, created.Data.PromptID);
        Assert.Equal("Prompt de prueba", created.Data.PromptName);
        Assert.Equal(ticketStatusId, created.Data.TicketStatusID);
        Assert.False(string.IsNullOrWhiteSpace(created.Data.TicketStatusName));
        Assert.False(created.Data.IsDevSession);

        var listed = Assert.Single((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
        Assert.Equal(created.Data.AgentSessionConfigID, listed.AgentSessionConfigID);

        // Omitir prompt y estado los borra: es la unica forma de poder quitarlos.
        await business.UpdateAsync(new UpdateAgentSessionConfigRq
        {
            AgentSessionConfigID = created.Data.AgentSessionConfigID,
            Name = "Preset sin ataduras",
            AgentID = agentId
        });

        var updated = Assert.Single((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
        Assert.Equal("Preset sin ataduras", updated.Name);
        Assert.Null(updated.PromptID);
        Assert.Null(updated.PromptName);
        Assert.Null(updated.TicketStatusID);
        Assert.Null(updated.TicketStatusName);

        await business.DeleteAsync(new DeleteAgentSessionConfigRq
        {
            AgentSessionConfigID = created.Data.AgentSessionConfigID
        });

        Assert.Empty((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
    }

    [Fact]
    public async Task Create_allows_several_presets_for_the_same_status()
    {
        var (agentId, promptId) = await SeedAsync();
        var ticketStatusId = await FirstTicketStatusIdAsync();

        await business.AddAsync(new AddAgentSessionConfigRq
        {
            Name = "Preset A",
            AgentID = agentId,
            PromptID = promptId,
            TicketStatusID = ticketStatusId
        });
        await business.AddAsync(new AddAgentSessionConfigRq
        {
            Name = "Preset B",
            AgentID = agentId,
            TicketStatusID = ticketStatusId
        });

        var listed = (await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs;
        Assert.Equal(2, listed.Count);
        Assert.All(listed, config => Assert.Equal(ticketStatusId, config.TicketStatusID));
    }

    [Fact]
    public async Task Create_rejects_unknown_ticket_status()
    {
        var (agentId, _) = await SeedAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            business.AddAsync(new AddAgentSessionConfigRq
            {
                Name = "Preset con estado inventado",
                AgentID = agentId,
                TicketStatusID = int.MaxValue
            }));

        Assert.Contains("estado de ticket", error.Message);
        Assert.Empty((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
    }

    [Fact]
    public async Task Create_rejects_unknown_agent()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            business.AddAsync(new AddAgentSessionConfigRq
            {
                Name = "Preset sin agente",
                AgentID = int.MaxValue
            }));

        Assert.Contains("agente", error.Message);
    }

    // FK_AgentSessionConfig_Prompt es ON DELETE SET NULL: borrar el prompt no puede tumbar el preset
    // ni bloquear el DELETE /prompts.
    [Fact]
    public async Task Deleting_the_prompt_clears_it_from_the_preset()
    {
        var (agentId, promptId) = await SeedAsync();
        await business.AddAsync(new AddAgentSessionConfigRq
        {
            Name = "Preset con prompt",
            AgentID = agentId,
            PromptID = promptId
        });

        await using (var conn = await fixture.Factory.OpenAsync())
        await using (var cmd = new SqlCommand("DELETE FROM owl.Prompt WHERE PromptID = @id;", conn))
        {
            cmd.Parameters.AddWithValue("@id", promptId);
            await cmd.ExecuteNonQueryAsync();
        }

        var orphan = Assert.Single((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
        Assert.Null(orphan.PromptID);
        Assert.Equal("Preset con prompt", orphan.Name);
    }

    // FK_AgentSessionConfig_Agent es ON DELETE CASCADE: sin agente el preset no puede arrancar nada.
    [Fact]
    public async Task Deleting_the_agent_removes_its_presets()
    {
        var (agentId, _) = await SeedAsync();
        await business.AddAsync(new AddAgentSessionConfigRq { Name = "Preset huerfano", AgentID = agentId });

        await using (var conn = await fixture.Factory.OpenAsync())
        await using (var cmd = new SqlCommand("DELETE FROM owl.Agent WHERE AgentConfigID = @id;", conn))
        {
            cmd.Parameters.AddWithValue("@id", agentId);
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Empty((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
    }

    // IsDevSession (mig. 112) va con COALESCE en el UPDATE: la casilla solo existe en the desktop client,
    // asi que un guardado que no mande el campo tiene que dejar la marca como estaba.
    [Fact]
    public async Task Dev_flag_is_stored_and_survives_an_update_that_omits_it()
    {
        var (agentId, _) = await SeedAsync();

        var created = await business.AddAsync(new AddAgentSessionConfigRq
        {
            Name = "Preset de desarrollo",
            AgentID = agentId,
            IsDevSession = true
        });

        Assert.True(created.Data.IsDevSession);

        await business.UpdateAsync(new UpdateAgentSessionConfigRq
        {
            AgentSessionConfigID = created.Data.AgentSessionConfigID,
            Name = "Preset de desarrollo renombrado",
            AgentID = agentId
        });

        var kept = Assert.Single((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
        Assert.Equal("Preset de desarrollo renombrado", kept.Name);
        Assert.True(kept.IsDevSession);

        await business.UpdateAsync(new UpdateAgentSessionConfigRq
        {
            AgentSessionConfigID = created.Data.AgentSessionConfigID,
            Name = "Preset de desarrollo renombrado",
            AgentID = agentId,
            IsDevSession = false
        });

        var cleared = Assert.Single((await business.GetAsync(new GetAgentSessionConfigsRq())).SessionConfigs);
        Assert.False(cleared.IsDevSession);
    }

    private async Task<(int AgentId, int PromptId)> SeedAsync()
    {
        await using var conn = await fixture.Factory.OpenAsync();
        await using var cmd = new SqlCommand("""
            INSERT INTO owl.Agent (LlmTypeID, Name)
            VALUES ((SELECT TOP 1 LlmTypeID FROM owl.LlmType ORDER BY LlmTypeID), N'Agente de prueba');
            DECLARE @agentId INT = CONVERT(INT, SCOPE_IDENTITY());

            INSERT INTO owl.Prompt (Name, Value) VALUES (N'Prompt de prueba', N'Contenido');
            SELECT @agentId, CONVERT(INT, SCOPE_IDENTITY());
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private async Task<int> FirstTicketStatusIdAsync()
    {
        await using var conn = await fixture.Factory.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT TOP 1 TicketStatusID FROM owl.TicketStatus ORDER BY TicketStatusID;", conn);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private void Clean()
    {
        using var conn = new SqlConnection(fixture.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand(
            "DELETE FROM owl.AgentSessionConfig; DELETE FROM owl.AgentPrompt; DELETE FROM owl.Agent; DELETE FROM owl.Prompt;", conn);
        cmd.ExecuteNonQuery();
    }
}
