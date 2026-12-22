using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Lookup;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Lookups;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Business.Cache;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Datas.Cache;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Integration;

// Catalogo owl.Skill expuesto por OwlAgents (POST /skills, POST /skill, PUT /skills) y la columna
// Skills de owl.vw_OwlAgentsCache. Sin Value en el listado/cache: el markdown viaja solo en el
// detalle. Usa nombres unicos para no chocar con filas sembradas.
[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class SkillLookupTests
{
    private const string SkillName = "zz-owlagents-test-skill";

    private readonly IntegrationDatabaseFixture _fx;
    private readonly AgentSessionBusiness _business;
    private readonly AgentsCacheBusiness _cache;

    public SkillLookupTests(IntegrationDatabaseFixture fx)
    {
        _fx = fx;
        _business = new AgentSessionBusiness(
            fx.Factory, new MachineDatabase(), new AgentSessionDatabase(), new AgentSessionAuxDatabase(),
            new AgentWorkspaceDatabase(), new AgentApiClientDatabase(), new LookupDatabase(), new NoopSender(),
            new FakeLocalAgentRuntime("TEST-MACHINE"),
            FakeAgentProvider.BuildDefaultRegistry(), new SingleUserAgentCallerContext(), [],
            Options.Create(new AgentRuntimeOptions()), NullLogger<AgentSessionBusiness>.Instance);
        _cache = new AgentsCacheBusiness(fx.Factory, new AgentsCacheDatabase());
        ResetTestSkill();
    }

    [Fact]
    public async Task ListSkills_ReturnsSeededSkillWithoutValue()
    {
        var id = InsertSkill("lista", "# markdown");

        var rs = await _business.GetSkillsAsync(new GetSkillsRq());

        var skill = Assert.Single(rs.Skills, s => s.SkillID == id);
        Assert.Equal(SkillName, skill.Name);
        Assert.Equal("lista", skill.Description);
    }

    [Fact]
    public async Task GetSkill_ReturnsValue_AndMissingIdIsNull()
    {
        var id = InsertSkill("detalle", "# hola");

        var found = await _business.GetSkillAsync(new GetSkillRq { SkillID = id });
        var missing = await _business.GetSkillAsync(new GetSkillRq { SkillID = int.MaxValue });

        Assert.NotNull(found.Skill);
        Assert.Equal(SkillName, found.Skill.Name);
        Assert.Equal("detalle", found.Skill.Description);
        Assert.Equal("# hola", found.Skill.Value);
        Assert.True(found.Skill.ModifiedDate > DateTime.MinValue);
        Assert.Null(missing.Skill);
    }

    [Fact]
    public async Task UpdateSkill_WritesDescriptionAndValue()
    {
        var id = InsertSkill("antes", "# old");

        await _business.UpdateSkillAsync(new UpdateSkillRq
        {
            SkillID = id,
            Description = "  despues  ",
            Value = "# new"
        });

        var rs = await _business.GetSkillAsync(new GetSkillRq { SkillID = id });
        Assert.NotNull(rs.Skill);
        Assert.Equal("despues", rs.Skill.Description);
        Assert.Equal("# new", rs.Skill.Value);
    }

    [Fact]
    public async Task UpdateSkill_UnknownId_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _business.UpdateSkillAsync(new UpdateSkillRq { SkillID = int.MaxValue, Description = "x" }));
    }

    [Fact]
    public async Task AgentsCache_IncludesSkillsWithoutValue()
    {
        var id = InsertSkill("cache", "# no-debe-viajar");

        var rs = await _cache.GetAsync();

        var skill = Assert.Single(rs.Skills, s => s.SkillID == id);
        Assert.IsType<SkillData>(skill);
        Assert.Equal(SkillName, skill.Name);
        Assert.Equal("cache", skill.Description);
    }

    private int InsertSkill(string description, string value)
    {
        using var conn = new SqlConnection(_fx.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand("""
            INSERT INTO owl.Skill (Name, Description, Value)
            OUTPUT INSERTED.SkillID
            VALUES (@name, @description, @value);
            """, conn);
        cmd.Parameters.AddWithValue("@name", SkillName);
        cmd.Parameters.AddWithValue("@description", description);
        cmd.Parameters.AddWithValue("@value", value);
        return (int)cmd.ExecuteScalar()!;
    }

    private void ResetTestSkill()
    {
        using var conn = new SqlConnection(_fx.ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand("DELETE FROM owl.Skill WHERE Name = @name;", conn);
        cmd.Parameters.AddWithValue("@name", SkillName);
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
