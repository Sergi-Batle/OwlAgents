using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Tests;

// Lo que imprime el CLI sin --json. Interesa que la respuesta util salga siempre: el handle de la
// sesion, el estado y, cuando algo va mal, el motivo y como reanudar.
public sealed class AgentSummaryTests
{
    [Fact]
    public void ProvidersShowTheirThinkingLevelsAndCatalogId()
    {
        var summary = OwlSummary.Describe(new AgentProvidersResult(
            [Provider("grok", 4, ["low", "medium", "high"])], 1));

        Assert.Contains("grok", summary);
        Assert.Contains("#4", summary);
        Assert.Contains("low/medium/high", summary);
        Assert.Contains("1 proveedores", summary);
    }

    // Un proveedor vivo en el runtime sin fila en owl.AgentProviderType es un hueco del catalogo:
    // se dice, no se oculta.
    [Fact]
    public void AProviderWithoutACatalogRowSaysSo()
    {
        var summary = OwlSummary.Describe(new AgentProvidersResult([Provider("nuevo", null, [])], 1));

        Assert.Contains("sin catalogo", summary);
        Assert.Contains("sin niveles", summary);
    }

    [Fact]
    public void AnEmptyWorkspaceCatalogPointsAtTheRawPathAlternative()
    {
        Assert.Contains("--repo", OwlSummary.Describe(new AgentWorkspacesResult([], 0)));
    }

    [Fact]
    public void ModelsListIdNameAndThinkingOptions()
    {
        var summary = OwlSummary.Describe(new AgentModelsResult(
            "grok", [new LlmTypeData(169, 4, "grok-4.6", "grok", "grok-4.6", "low,medium,high")], 1));

        Assert.Contains("169", summary);
        Assert.Contains("grok-4.6", summary);
        Assert.Contains("low,medium,high", summary);
    }

    [Fact]
    public void AgentListShowsTheProviderAndModelOfEachConfiguration()
    {
        var summary = OwlSummary.Describe(new AgentListResult(
        [
            new AgentConfigInfo(
                2, "demo-translations", 13, "GitHub / claude-sonnet-4.6", "pi",
                ["low", "high"], [new AgentConfigPrompt(2, 7, "demo_translate_web")],
                "github-copilot/claude-sonnet-4.6")
        ], 1, true));

        Assert.Contains("demo-translations", summary);
        Assert.Contains("pi", summary);
        Assert.Contains("github-copilot/claude-sonnet-4.6", summary);
        Assert.Contains("#13", summary);
        Assert.Contains("demo_translate_web", summary);
    }

    // El nivel por defecto decide con que thinking arranca el agente, asi que tiene que verse en la
    // lista; y un agente sin nivel guardado tiene que decir que arranca en high, no quedarse en
    // blanco como si no se supiera.
    [Fact]
    public void AgentListShowsTheThinkingEachAgentStartsWith()
    {
        var summary = OwlSummary.Describe(new AgentListResult(
        [
            new AgentConfigInfo(
                2, "con-nivel", 13, "grok-4.6", "grok", ["low", "high"], [], "grok-4.6", "low"),
            new AgentConfigInfo(
                3, "sin-nivel", 13, "grok-4.6", "grok", ["low", "high"], [], "grok-4.6")
        ], 2));

        Assert.Contains("\tlow\n", summary, StringComparison.Ordinal);
        Assert.Contains("high (por defecto)", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentWithoutModelInTheCatalogSaysSoInsteadOfInventingAProvider()
    {
        var summary = OwlSummary.Describe(new AgentListResult(
            [new AgentConfigInfo(3, "huerfano", 900, "", "", [], [])], 1));

        Assert.Contains("(sin proveedor)", summary);
        Assert.Contains("(sin modelId)", summary);
    }

    // owl_agent_machines existe para no tener que averiguar en que PC se esta: el resumen dice el
    // host, el usuario de Windows y cual de las filas es esta maquina.
    [Fact]
    public void MachinesSayWhichRowIsThisPc()
    {
        var summary = OwlSummary.Describe(new AgentMachinesResult(
            [
                new MachineData("OTRO", DisplayName: "portatil", IsOnline: true, RuntimeAvailable: true),
                new MachineData("PRIMARY", DisplayName: "sobremesa", IsOnline: true, RuntimeAvailable: true)
            ],
            2,
            new HostInfo("PRIMARY", "primary", "PRIMARY", @"C:\work", "Windows"),
            "PRIMARY"));

        Assert.Contains("host PRIMARY", summary, StringComparison.Ordinal);
        Assert.Contains(@"PRIMARY\primary", summary, StringComparison.Ordinal);
        Assert.Contains("sobremesa\t(local)", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("portatil\t(local)", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void MachinesSayWhenThisPcIsNotRegistered()
    {
        var summary = OwlSummary.Describe(new AgentMachinesResult(
            [new MachineData("OTRO", DisplayName: "portatil", IsOnline: true, RuntimeAvailable: true)],
            1,
            new HostInfo("PRIMARY", "primary", "PRIMARY", @"C:\work", "Windows")));

        Assert.Contains("este host no esta registrado", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionsSayWhereEachOneRuns()
    {
        var summary = OwlSummary.Describe(new AgentSessionListResult(
        [
            Session(AgentSessionStatus.Idle) with { WorkspaceId = "repos" },
            Session(AgentSessionStatus.Running)
        ], 2));

        Assert.Contains("workspace:repos", summary);
        Assert.Contains(@"C:\repo", summary);
        Assert.Contains("2 sesiones", summary);
        Assert.Contains("terminadas excluidas", summary);
    }

    [Fact]
    public void StartAlwaysPrintsTheHandleAndTheDestination()
    {
        var summary = OwlSummary.Describe(new AgentStartResult(
            Session(AgentSessionStatus.Queued), "workspace:repos", [], 0));

        Assert.Contains("session s1", summary);
        Assert.Contains("workspace:repos", summary);
        Assert.Contains("Queued", summary);
    }

    // Una espera agotada no pierde la sesion: el resumen dice como volver a engancharse.
    [Fact]
    public void AnExhaustedWaitExplainsHowToResume()
    {
        var summary = OwlSummary.Describe(new AgentStartResult(
            Session(AgentSessionStatus.Running), @"C:\repo", [], 3, Waited: true, TimedOut: true));

        Assert.Contains("owlagents agent output --session s1 --follow", summary);
    }

    [Fact]
    public void AFailedTurnShowsTheReason()
    {
        var summary = OwlSummary.Describe(new AgentTurnResult(
            "s1",
            Session(AgentSessionStatus.Failed) with { StatusReason = "grok sin login" },
            [],
            0,
            Waited: true));

        Assert.Contains("fallo: grok sin login", summary);
    }

    [Fact]
    public void AWaitThatProducedNothingSaysSoInsteadOfLookingEmpty()
    {
        var summary = OwlSummary.Describe(new AgentTurnResult(
            "s1", Session(AgentSessionStatus.Idle), [], 0, Waited: true));

        Assert.Contains("sin salida en este turno", summary);
    }

    [Fact]
    public void OutputCarriesTheCursorSoThePollingCanContinue()
    {
        var summary = OwlSummary.Describe(new AgentOutputResult(
            "s1",
            Session(AgentSessionStatus.Idle),
            [new AgentMessage("agent", 1, 2, default, "hecho")],
            2));

        Assert.Contains("lastSeq 2", summary);
        Assert.Contains("hecho", summary);
    }

    [Fact]
    public void UsageWithoutProviderNumbersSaysItInsteadOfShowingZeros()
    {
        Assert.Contains(
            "sin uso reportado",
            OwlSummary.Describe(new AgentUsageResult("s1", null, [], 0)));
    }

    [Fact]
    public void FileChangesListPathAndKind()
    {
        var summary = OwlSummary.Describe(new AgentFileChangesResult(
            "s1", [new SessionFileChangeData(4, "OwlAgents.Cli/Program.cs", "update")], 1, 4));

        Assert.Contains("OwlAgents.Cli/Program.cs", summary);
        Assert.Contains("update", summary);
        Assert.Contains("lastSeq 4", summary);
    }

    [Fact]
    public void AModelChangeSaysWhenItApplies()
    {
        var summary = OwlSummary.Describe(new AgentModelChangeResult(
            Session(AgentSessionStatus.Idle) with { LlmTypeID = 169, Thinking = "high" }));

        Assert.Contains("#169", summary);
        Assert.Contains("siguiente turno", summary);
    }

    // Un stop aceptado pero aun no reflejado no debe leerse como "no hacia falta pararla".
    [Fact]
    public void AStopThatTheManagerHasNotAppliedYetSaysSo()
    {
        Assert.Contains(
            "stop solicitado",
            OwlSummary.Describe(new AgentStopResult("s1", Session(AgentSessionStatus.Idle))));

        Assert.DoesNotContain(
            "stop solicitado",
            OwlSummary.Describe(new AgentStopResult("s1", Session(AgentSessionStatus.Stopped))));
    }

    [Fact]
    public void MachinesShowTheirPresenceAndRuntime()
    {
        var summary = OwlSummary.Describe(new AgentMachinesResult(
        [
            new MachineData("PRIMARY", DisplayName: "PRIMARY (local)", IsOnline: true, RuntimeAvailable: true),
            new MachineData("OTRA", DisplayName: "Otra", IsOnline: true),
            new MachineData("VIEJA", DisplayName: "Vieja")
        ], 3));

        Assert.Contains("PRIMARY\tonline\t", summary);
        Assert.Contains("online (sin runtime)", summary);
        Assert.Contains("offline", summary);
    }

    private static AgentProviderInfo Provider(string key, int? id, IReadOnlyList<string> thinking) =>
        new(key, key, id, [], true, true, true, true, false, false, false, true, thinking, null);

    private static AgentSessionData Session(AgentSessionStatus status) =>
        new(InternalSessionId: "s1", Provider: "grok", Repo: @"C:\repo", Status: status);
}
