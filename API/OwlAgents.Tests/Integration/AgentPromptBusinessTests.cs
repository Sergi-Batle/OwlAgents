using Microsoft.Data.SqlClient;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Prompts;
using OwlAgents.Core.Business.Agent;
using OwlAgents.Core.Business.Prompt;
using OwlAgents.Database.Datas.Agent;
using OwlAgents.Database.Datas.Prompt;
using Xunit;

namespace OwlAgents.Tests.Integration;

[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class AgentPromptBusinessTests
{
    private readonly IntegrationDatabaseFixture fixture;
    private readonly AgentConfigBusiness business;

    public AgentPromptBusinessTests(IntegrationDatabaseFixture fixture)
    {
        this.fixture = fixture;
        business = new AgentConfigBusiness(fixture.Factory, new AgentConfigDatabase());
        Clean();
    }

    [Fact]
    public async Task Assign_list_and_unassign_prompt()
    {
        var (agentId, promptId) = await SeedAsync();

        var assigned = await business.AssignPromptAsync(new AssignAgentPromptRq
        {
            AgentID = agentId,
            PromptID = promptId
        });

        Assert.Equal(agentId, assigned.Data.AgentID);
        Assert.Equal(promptId, assigned.Data.PromptID);
        Assert.Equal("Prompt de prueba", assigned.Data.PromptName);

        var listed = await business.GetPromptsAsync(new GetAgentPromptsRq { AgentID = agentId });
        Assert.Single(listed.Prompts);
        Assert.Equal(assigned.Data.AgentPromptID, listed.Prompts[0].AgentPromptID);

        await business.UnassignPromptAsync(new UnassignAgentPromptRq
        {
            AgentPromptID = assigned.Data.AgentPromptID
        });

        var empty = await business.GetPromptsAsync(new GetAgentPromptsRq { AgentID = agentId });
        Assert.Empty(empty.Prompts);
    }

    [Fact]
    public async Task Add_prompt_persists_name_and_value()
    {
        var promptBusiness = new PromptBusiness(fixture.Factory, new PromptDatabase());

        var created = await promptBusiness.AddPromptAsync(new AddPromptRq
        {
            Name = "Prompt nuevo",
            Value = "Contenido"
        });

        var loaded = Assert.Single((await promptBusiness.GetPromptsAsync(new GetPromptsRq())).Prompts);
        Assert.Equal(created.Data.PromptID, loaded.PromptID);
        Assert.Equal("Prompt nuevo", loaded.Name);
        Assert.Equal("Contenido", loaded.Value);
    }

    [Fact]
    public async Task Update_prompt_persists_name_and_value()
    {
        var (_, promptId) = await SeedPromptAsync();
        var promptBusiness = new PromptBusiness(fixture.Factory, new PromptDatabase());

        await promptBusiness.UpdatePromptAsync(new UpdatePromptRq
        {
            PromptID = promptId,
            Name = "  Prompt editado  ",
            Value = "  Contenido editado  "
        });

        var updated = Assert.Single((await promptBusiness.GetPromptsAsync(new GetPromptsRq())).Prompts);
        Assert.Equal("Prompt editado", updated.Name);
        Assert.Equal("Contenido editado", updated.Value);
    }

    [Fact]
    public async Task Assign_rejects_duplicate_prompt()
    {
        var (agentId, promptId) = await SeedAsync();
        var rq = new AssignAgentPromptRq { AgentID = agentId, PromptID = promptId };
        await business.AssignPromptAsync(rq);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => business.AssignPromptAsync(rq));
        Assert.Contains("ya esta asignado", error.Message);
    }

    [Fact]
    public async Task Create_agent_assigns_selected_prompts()
    {
        var (llmTypeId, promptId) = await SeedPromptAsync();

        var created = await business.AddAsync(new AddAgentConfigRq
        {
            LlmTypeID = llmTypeId,
            Name = "Agente con prompt",
            PromptIDs = [promptId]
        });

        var listed = await business.GetPromptsAsync(new GetAgentPromptsRq
        {
            AgentID = created.Data.AgentConfigID
        });

        var assignment = Assert.Single(listed.Prompts);
        Assert.Equal(promptId, assignment.PromptID);
        Assert.Equal("Prompt de alta", assignment.PromptName);
    }

    [Fact]
    public async Task Create_agent_rolls_back_when_prompt_does_not_exist()
    {
        var (llmTypeId, _) = await SeedPromptAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => business.AddAsync(new AddAgentConfigRq
        {
            LlmTypeID = llmTypeId,
            Name = "Agente no persistido",
            PromptIDs = [int.MaxValue]
        }));

        await using var conn = await fixture.Factory.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT COUNT(*) FROM owl.Agent WHERE Name = N'Agente no persistido';", conn);
        Assert.Equal(0, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Update_agent_persists_name_description_and_model()
    {
        var (llmTypeId, _) = await SeedPromptAsync();
        var created = await business.AddAsync(new AddAgentConfigRq
        {
            LlmTypeID = llmTypeId,
            Name = "Agente inicial",
            Description = "Descripcion inicial"
        });

        var replacementLlmTypeId = await FindAlternativeLlmTypeAsync(llmTypeId);
        await business.UpdateAsync(new UpdateAgentConfigRq
        {
            AgentConfigID = created.Data.AgentConfigID,
            LlmTypeID = replacementLlmTypeId,
            Name = "  Agente editado  ",
            Description = "  Descripcion editada  "
        });

        var updated = Assert.Single((await business.GetAsync(new GetAgentConfigsRq())).Agents);
        Assert.Equal("Agente editado", updated.Name);
        Assert.Equal("Descripcion editada", updated.Description);
        Assert.Equal(replacementLlmTypeId, updated.LlmTypeID);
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

    private async Task<(int LlmTypeId, int PromptId)> SeedPromptAsync()
    {
        await using var conn = await fixture.Factory.OpenAsync();
        await using var cmd = new SqlCommand("""
            DECLARE @llmTypeId INT = (SELECT TOP 1 LlmTypeID FROM owl.LlmType ORDER BY LlmTypeID);
            INSERT INTO owl.Prompt (Name, Value) VALUES (N'Prompt de alta', N'Contenido');
            SELECT @llmTypeId, CONVERT(INT, SCOPE_IDENTITY());
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private async Task<int> FindAlternativeLlmTypeAsync(int currentLlmTypeId)
    {
        await using var conn = await fixture.Factory.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT TOP 1 LlmTypeID FROM owl.LlmType WHERE LlmTypeID <> @id ORDER BY LlmTypeID;", conn);
        cmd.Parameters.AddWithValue("@id", currentLlmTypeId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private void Clean()
    {
        using var conn = new SqlConnection(fixture.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand(
            "DELETE FROM owl.AgentPrompt; DELETE FROM owl.Agent; DELETE FROM owl.Prompt;", conn);
        cmd.ExecuteNonQuery();
    }
}
