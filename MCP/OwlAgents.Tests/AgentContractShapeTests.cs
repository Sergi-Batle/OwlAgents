using System.Text.Json;
using OwlAgents.Core.Models;

namespace OwlAgents.Tests;

/// <summary>
/// Los DTOs de agente de OwlAgents.Core son una COPIA de OwlAgents.Contracts (backend), no una referencia: nada obliga
/// a que sigan casando. Esta prueba fija los nombres que viajan por el cable, que es exactamente lo
/// que se rompe en silencio si alguien renombra un miembro aqui (un campo con otro nombre no falla:
/// llega con el valor por defecto y la sesion arranca mal configurada).
/// </summary>
public sealed class AgentContractShapeTests
{
    [Fact]
    public void StartSessionRqKeepsTheFieldNamesTheApiBinds()
    {
        var json = Serialize(new StartSessionRq
        {
            MachineId = "PRIMARY",
            Provider = "grok",
            Repo = @"C:\repo",
            Worktree = @"C:\wt",
            WorkspaceId = "repos",
            RelativePath = "DEMO/CommonCore",
            Prompt = "haz algo",
            IdempotencyKey = "k",
            LlmTypeID = 169,
            Thinking = "high",
            Title = "t",
            ExternalRefType = "ticket",
            ExternalRefId = "TASK-1"
        });

        AssertNames(json,
            "machineId", "provider", "repo", "worktree", "workspaceId", "relativePath", "prompt",
            "idempotencyKey", "llmTypeID", "thinking", "title", "externalRefType", "externalRefId");
    }

    [Fact]
    public void TheOtherRequestsKeepTheirFieldNames()
    {
        AssertNames(
            Serialize(new SendSessionMessageRq
            {
                InternalSessionId = "s1",
                Message = "hola",
                IdempotencyKey = "k",
                Kind = "followUp"
            }),
            "internalSessionId", "message", "idempotencyKey", "kind");

        AssertNames(
            Serialize(new GetSessionOutputRq { InternalSessionId = "s1", AfterSeq = 4, MaxLines = 10 }),
            "internalSessionId", "afterSeq", "maxLines");

        AssertNames(
            Serialize(new GetSessionsRq { MachineId = "PRIMARY", IncludeCompleted = true }),
            "machineId", "includeCompleted");

        AssertNames(
            Serialize(new UpdateSessionModelRq
            {
                InternalSessionId = "s1",
                LlmTypeID = 169,
                Thinking = "high"
            }),
            "internalSessionId", "llmTypeID", "thinking");

        AssertNames(
            Serialize(new GetSessionFileChangesRq { InternalSessionId = "s1" }),
            "internalSessionId");

        AssertNames(Serialize(new StopSessionRq { InternalSessionId = "s1" }), "internalSessionId");
        AssertNames(Serialize(new GetLlmTypesRq { AgentProviderTypeID = 4 }), "agentProviderTypeID");
        AssertNames(Serialize(new GetAgentPromptsRq { AgentID = 2 }), "agentID");
    }

    // Los nulos no se mandan: un null explicito pisaria el default del contrato del backend, donde
    // Repo y Prompt son strings no anulables.
    [Fact]
    public void NullOptionalsAreOmittedInsteadOfSentAsNull()
    {
        var json = Serialize(new StartSessionRq { Provider = "grok", Repo = @"C:\repo", Prompt = "x" });

        Assert.DoesNotContain("workspaceId", json, StringComparison.Ordinal);
        Assert.DoesNotContain("llmTypeID", json, StringComparison.Ordinal);
        Assert.Contains("\"repo\"", json, StringComparison.Ordinal);
    }

    // La API serializa SessionStatus como entero: leerlo como texto dejaria toda espera sin saber
    // cuando termina el turno.
    [Fact]
    public void SessionStatusIsReadAsTheIntegerTheApiSends()
    {
        var session = JsonSerializer.Deserialize<AgentSessionData>(
            """{"internalSessionId":"s1","status":4,"lastSeq":9,"llmTypeID":169}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(session);
        Assert.Equal(AgentSessionStatus.Idle, session.Status);
        Assert.Equal(9, session.LastSeq);
        Assert.Equal(169, session.LlmTypeID);
    }

    [Fact]
    public void ResponsesAreReadWithTheNamesTheApiSends()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var output = JsonSerializer.Deserialize<GetSessionOutputRs>(
            """
            {"output":[{"seq":3,"stream":"agent","chunk":"hola","phase":"final","messageId":"m1"}],
             "lastSeq":3,"session":{"internalSessionId":"s1","status":4}}
            """,
            options);
        Assert.NotNull(output);
        Assert.Equal(3, output.LastSeq);
        Assert.Equal("hola", Assert.Single(output.Output!).Chunk);
        Assert.Equal(AgentSessionStatus.Idle, output.Session!.Status);

        var models = JsonSerializer.Deserialize<GetLlmTypesRs>(
            """{"llmTypes":[{"llmTypeID":169,"agentProviderTypeID":4,"name":"grok-4.6","modelId":"grok-4.6","thinkingOptions":"low,medium,high"}]}""",
            options);
        Assert.Equal(169, Assert.Single(models!.LlmTypes!).LlmTypeID);

        var providers = JsonSerializer.Deserialize<GetAgentProvidersRs>(
            """{"agentProviders":[{"agentProviderTypeID":4,"name":"grok","providerKey":"grok"}]}""",
            options);
        Assert.Equal("grok", Assert.Single(providers!.AgentProviders!).ProviderKey);

        var workspaces = JsonSerializer.Deserialize<GetAgentWorkspacesRs>(
            """{"workspaces":[{"workspaceId":"repos","name":"Repos DEMO","rootPath":"C:\\work\\repos","isEnabled":true}]}""",
            options);
        Assert.Equal("repos", Assert.Single(workspaces!.Workspaces!).WorkspaceId);

        var capabilities = JsonSerializer.Deserialize<GetAgentProviderCapabilitiesRs>(
            """{"providers":[{"providerKey":"grok","supportsResume":true,"thinkingLevels":["low","medium","high"]}]}""",
            options);
        var capability = Assert.Single(capabilities!.Providers!);
        Assert.True(capability.SupportsResume);
        Assert.Equal(3, capability.ThinkingLevels!.Count);
    }

    private static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, OwlAgents.Core.Infrastructure.OwlApiClient.JsonOptions);

    // El arranque ya no cruza el catalogo de modelos: saca proveedor, modelo y thinking de esta fila.
    // Si un nombre deja de casar con el endpoint, el campo llega vacio y ningun agente se puede
    // arrancar, asi que el contrato se fija aqui.
    [Fact]
    public void AgentConfigDataKeepsTheFieldNamesTheEnrichedEndpointReturns()
    {
        var json = Serialize(new AgentConfigData(
            2, 169, "grok-4.6", "demo-translations", "traduce webs", "high", "grok", "grok-4.6",
            "low,medium,high"));

        AssertNames(json,
            "agentConfigID", "llmTypeID", "llmTypeName", "name", "description", "defaultThinking",
            "providerKey", "modelId", "thinkingOptions");
    }

    private static void AssertNames(string json, params string[] names)
    {
        using var document = JsonDocument.Parse(json);
        var actual = document.RootElement.EnumerateObject().Select(property => property.Name).ToList();
        foreach (var name in names)
        {
            Assert.Contains(name, actual);
        }
    }
}
