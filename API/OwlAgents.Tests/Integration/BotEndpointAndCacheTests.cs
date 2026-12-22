using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.BaseTypes.Entities.Agent;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Cache;
using OwlAgents.Core.Business.Agent;
using OwlAgents.Core.Business.Cache;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agent;
using OwlAgents.Database.Datas.Cache;
using Xunit;

namespace OwlAgents.Tests.Integration;

// Use the disposable integration database, never the application's database.
[Trait("Category", "Integration")]
[Collection("Integration")]
public sealed class BotEndpointAndCacheTests(IntegrationDatabaseFixture fixture) : IAsyncLifetime
{
    private readonly TestSqlConnectionFactory factory = fixture.Factory;
    private readonly List<int> botIds = [];
    private readonly string prefix = "zz-bot-test-" + Guid.NewGuid().ToString("N");
    private WebApplication app = null!;
    private HttpClient client = null!;
    private int agentId;
    private int skillId;
    private int shapeId;

    public async Task InitializeAsync()
    {
        await using (var conn = await factory.OpenAsync())
        await using (var cmd = new SqlCommand("""
            INSERT INTO owl.Agent (LlmTypeID, Name)
            VALUES ((SELECT TOP(1) LlmTypeID FROM owl.LlmType ORDER BY LlmTypeID), @name);
            DECLARE @agent INT = CONVERT(INT, SCOPE_IDENTITY());
            INSERT INTO owl.Skill (Name) VALUES (@name);
            SELECT @agent, CONVERT(INT, SCOPE_IDENTITY()),
                   (SELECT BotShapeTypeID FROM owl.BotShapeType WHERE Name=N'sphere');
            """, conn))
        {
            cmd.Parameters.AddWithValue("@name", prefix);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            agentId = reader.GetInt32(0);
            skillId = reader.GetInt32(1);
            shapeId = reader.GetInt32(2);
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "BotTests" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer(); // Transporte en memoria; no abre puerto ni ejecuta la API real.
        builder.Services.AddSingleton<IAgentDbConnectionFactory>(factory);
        builder.Services.AddScoped<BotDatabase>();
        builder.Services.AddScoped<AgentConfigDatabase>();
        builder.Services.AddScoped<BotBusiness>();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<AgentExceptionHandler>();
        builder.Services.AddAuthentication("BotTest")
            .AddScheme<AuthenticationSchemeOptions, BotTestAuthentication>("BotTest", _ => { });
        builder.Services.AddAuthorizationBuilder().AddPolicy("AgentApi", p => p.RequireAuthenticatedUser());
        app = builder.Build();
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapBotEndpoints();
        await app.StartAsync();
        client = app.GetTestClient();
    }

    [Theory]
    [InlineData("/api/v1/agents")]
    [InlineData("/api/agents")]
    public async Task Create_search_update_and_delete_return_the_fixed_contract(string root)
    {
        var created = await AddAsync(root, new AddBotRq
        {
            Name = "  " + prefix + "  ", AgentID = agentId, BotShapeTypeID = shapeId,
            SkillID = skillId, Color = "#aB12Cd"
        });
        Assert.Equal(prefix, created.Name);
        Assert.Equal(agentId, created.AgentID);
        Assert.Equal(prefix, created.AgentName);
        Assert.Equal(skillId, created.SkillID);
        Assert.Equal(prefix, created.SkillName);
        Assert.Equal("sphere", created.ShapeName);
        Assert.Equal("#aB12Cd", created.Color);

        using var search = await client.PostAsJsonAsync(root + "/bots/search", new GetBotsRq());
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var listed = await search.Content.ReadFromJsonAsync<GetBotsRs>();
        Assert.Contains(listed!.Bots, b => b.BotID == created.BotID);

        using var update = await client.PutAsJsonAsync(root + "/bots", new UpdateBotRq
        {
            BotID = created.BotID, Name = prefix + "-editado", BotShapeTypeID = shapeId
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var updated = (await update.Content.ReadFromJsonAsync<UpdateBotRs>())!.Data;
        Assert.Equal(created.BotID, updated.BotID);
        Assert.Equal(prefix + "-editado", updated.Name);
        Assert.Null(updated.AgentID);
        Assert.Null(updated.AgentName);
        Assert.Null(updated.SkillID);
        Assert.Null(updated.SkillName);
        Assert.Null(updated.Color);

        using var request = new HttpRequestMessage(HttpMethod.Delete, root + "/bots")
        {
            Content = JsonContent.Create(new DeleteBotRq { BotID = created.BotID })
        };
        using var deleted = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await deleted.Content.ReadAsByteArrayAsync());
        Assert.DoesNotContain((await Business().GetAsync(new GetBotsRq())).Bots, b => b.BotID == created.BotID);
    }

    [Fact]
    public async Task Null_name_agent_skill_and_color_survive_search_and_cache()
    {
        var bot = await AddAsync("/api/v1/agents", new AddBotRq { BotShapeTypeID = shapeId });
        var listed = Assert.Single((await Business().GetAsync(new GetBotsRq())).Bots, b => b.BotID == bot.BotID);
        Assert.Null(listed.Name);
        Assert.Null(listed.AgentID);
        Assert.Null(listed.SkillID);
        var cache = await CacheAsync();
        var cached = Assert.Single(cache.Bots, b => b.BotID == bot.BotID);
        Assert.Equal(JsonSerializer.Serialize(bot), JsonSerializer.Serialize(cached));
        Assert.Equal(25, cache.BotShapeTypes.Count);
        Assert.Contains(cache.BotShapeTypes, sh => sh.BotShapeTypeID == shapeId && sh.Name == "sphere");
        Assert.NotEmpty(cache.AgentProviders);
        Assert.NotEmpty(cache.LlmTypes);
        Assert.NotEmpty(cache.TicketStatuses);
    }

    [Fact]
    public async Task Update_persists_shape_references_and_color_and_returns_resolved_names()
    {
        var bot = await AddAsync("/api/v1/agents", new AddBotRq { BotShapeTypeID = shapeId });
        var shape = (await CacheAsync()).BotShapeTypes.First(sh => sh.BotShapeTypeID != shapeId);
        using var response = await client.PutAsJsonAsync("/api/v1/agents/bots", new UpdateBotRq
        {
            BotID = bot.BotID, Name = "  " + prefix + "  ", AgentID = agentId,
            BotShapeTypeID = shape.BotShapeTypeID, SkillID = skillId, Color = "#123ABC"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = (await response.Content.ReadFromJsonAsync<UpdateBotRs>())!.Data;
        Assert.Equal(prefix, updated.Name);
        Assert.Equal(shape.Name, updated.ShapeName);
        Assert.Equal(shape.BotShapeTypeID, updated.BotShapeTypeID);
        Assert.Equal(prefix, updated.AgentName);
        Assert.Equal(agentId, updated.AgentID);
        Assert.Equal(prefix, updated.SkillName);
        Assert.Equal(skillId, updated.SkillID);
        Assert.Equal("#123ABC", updated.Color);
        var cached = Assert.Single((await CacheAsync()).Bots, b => b.BotID == bot.BotID);
        Assert.Equal(JsonSerializer.Serialize(updated), JsonSerializer.Serialize(cached));
    }

    [Fact]
    public async Task Several_bots_share_an_agent_and_deleting_references_preserves_them()
    {
        var first = await AddAsync("/api/v1/agents", new AddBotRq
        {
            Name = prefix, AgentID = agentId, SkillID = skillId, BotShapeTypeID = shapeId
        });
        var second = await AddAsync("/api/v1/agents", new AddBotRq
        {
            Name = prefix + "-2", AgentID = agentId, SkillID = skillId, BotShapeTypeID = shapeId
        });
        await using var conn = await factory.OpenAsync();
        await using var cmd = new SqlCommand(
            "DELETE FROM owl.Agent WHERE AgentConfigID=@agent; DELETE FROM owl.Skill WHERE SkillID=@skill;", conn);
        cmd.Parameters.AddWithValue("@agent", agentId);
        cmd.Parameters.AddWithValue("@skill", skillId);
        await cmd.ExecuteNonQueryAsync();
        var bots = (await Business().GetAsync(new GetBotsRq())).Bots.Where(b => botIds.Contains(b.BotID)).ToList();
        Assert.Equal(2, bots.Count);
        Assert.All(bots, b =>
        {
            Assert.Null(b.AgentID);
            Assert.Null(b.AgentName);
            Assert.Null(b.SkillID);
            Assert.Null(b.SkillName);
        });
        var cache = await CacheAsync();
        Assert.Contains(cache.Bots, b => b.BotID == first.BotID && b.AgentID == null && b.SkillID == null);
        Assert.Contains(cache.Bots, b => b.BotID == second.BotID && b.AgentID == null && b.SkillID == null);
    }

    [Theory]
    [InlineData("shape", "forma")]
    [InlineData("agent", "agente")]
    [InlineData("skill", "skill")]
    public async Task Unknown_references_fail_on_create_and_update_without_changing_the_bot(string field, string message)
    {
        var rq = new AddBotRq
        {
            Name = prefix, BotShapeTypeID = field == "shape" ? int.MaxValue : shapeId,
            AgentID = field == "agent" ? int.MaxValue : null,
            SkillID = field == "skill" ? int.MaxValue : null
        };
        using var rejected = await client.PostAsJsonAsync("/api/v1/agents/bots", rq);
        await AssertValidationAsync(rejected, message);
        Assert.DoesNotContain((await Business().GetAsync(new GetBotsRq())).Bots, b => b.Name == prefix);

        var bot = await AddAsync("/api/v1/agents", new AddBotRq { Name = prefix, BotShapeTypeID = shapeId });
        using var update = await client.PutAsJsonAsync("/api/v1/agents/bots", new UpdateBotRq
        {
            BotID = bot.BotID, Name = prefix + "-invalido", BotShapeTypeID = rq.BotShapeTypeID,
            AgentID = rq.AgentID, SkillID = rq.SkillID
        });
        await AssertValidationAsync(update, message);
        Assert.Equal(prefix, Assert.Single((await Business().GetAsync(new GetBotsRq())).Bots, b => b.BotID == bot.BotID).Name);
    }

    [Fact]
    public async Task Invalid_fields_and_missing_bots_return_problem_details()
    {
        using var color = await client.PostAsJsonAsync("/api/v1/agents/bots",
            new AddBotRq { BotShapeTypeID = shapeId, Color = "#xyz" });
        await AssertValidationAsync(color, "Color");
        using var name = await client.PostAsJsonAsync("/api/v1/agents/bots",
            new AddBotRq { BotShapeTypeID = shapeId, Name = new string('a', 101) });
        await AssertValidationAsync(name, "Name");
        using var update = await client.PutAsJsonAsync("/api/v1/agents/bots",
            new UpdateBotRq { BotID = int.MaxValue, BotShapeTypeID = shapeId });
        await AssertValidationAsync(update, "no existe");
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/agents/bots")
        {
            Content = JsonContent.Create(new DeleteBotRq { BotID = int.MaxValue })
        };
        using var delete = await client.SendAsync(request);
        await AssertValidationAsync(delete, "no existe");
    }

    [Fact]
    public async Task Cache_preserves_the_old_projection_and_resolves_names()
    {
        var bot = await AddAsync("/api/v1/agents", new AddBotRq
        {
            Name = prefix, AgentID = agentId, BotShapeTypeID = shapeId, SkillID = skillId, Color = "#7B61FF"
        });
        var cache = await CacheAsync();
        Assert.Equal(JsonSerializer.Serialize(bot), JsonSerializer.Serialize(Assert.Single(cache.Bots, b => b.BotID == bot.BotID)));
        await using var conn = await factory.OpenAsync();
        await using var cmd = new SqlCommand("""
            SELECT GeneratedAtUtc, Prompts, AgentProviders, LlmTypes, Machines, Sessions,
                   AgentConfigs, Skills, SessionConfigs, TicketStatuses
            FROM owl.vw_OwlAgentsCache;
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(10, reader.FieldCount);
        Assert.Equal("TicketStatuses", reader.GetName(9));
    }

    [Fact]
    public void Both_route_groups_keep_the_agents_authorization_policy()
    {
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).ToList();
        Assert.Equal(8, endpoints.Count);
        Assert.All(endpoints, e => Assert.Contains(e.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>(),
            a => a.Policy == "AgentApi"));
    }

    private BotBusiness Business() => new(factory, new BotDatabase(), new AgentConfigDatabase());
    private Task<GetAgentsCacheRs> CacheAsync() => new AgentsCacheBusiness(factory, new AgentsCacheDatabase()).GetAsync();

    private async Task<BotData> AddAsync(string root, AddBotRq rq)
    {
        using var response = await client.PostAsJsonAsync(root + "/bots", rq);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bot = (await response.Content.ReadFromJsonAsync<AddBotRs>())!.Data;
        botIds.Add(bot.BotID);
        return bot;
    }

    private static async Task AssertValidationAsync(HttpResponseMessage response, string detail)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(AgentErrorCodes.Validation, json.RootElement.GetProperty("code").GetString());
        Assert.Contains(detail, json.RootElement.GetProperty("detail").GetString());
    }

    public async Task DisposeAsync()
    {
        client?.Dispose();
        if (app is not null) await app.DisposeAsync();
        await using var conn = await factory.OpenAsync();
        foreach (var id in botIds)
        {
            await using var delete = new SqlCommand("DELETE FROM owl.Bot WHERE BotID=@id;", conn);
            delete.Parameters.AddWithValue("@id", id);
            await delete.ExecuteNonQueryAsync();
        }
        await using var cmd = new SqlCommand("""
            DELETE FROM owl.Bot WHERE AgentID=@agent OR Name LIKE @prefix + '%';
            DELETE FROM owl.Agent WHERE AgentConfigID=@agent;
            DELETE FROM owl.Skill WHERE SkillID=@skill;
            """, conn);
        cmd.Parameters.AddWithValue("@agent", agentId);
        cmd.Parameters.AddWithValue("@skill", skillId);
        cmd.Parameters.AddWithValue("@prefix", prefix);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class BotTestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "bot-tests")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}

