using OwlAgents.Cli;

namespace OwlAgents.Tests;

// Contrato de la linea de comandos de `owlagents agent`. Solo parseo: no abre OwlAgents, no llama a
// OwlAgents.Api y no lee el fichero de --prompt-file (eso es E/S del runner).
public sealed class AgentCommandLineTests
{
    [Fact]
    public void StartReadsAgentThinkingAndDestination()
    {
        var command = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
        [
            "agent", "start",
            "--agent", "grok build",
            "--thinking", "high",
            "--repo", @"C:\work\Owl\MCPs\Owl",
            "--prompt", "haz algo",
            "--title", "OwlAgents MCP"
        ]));

        Assert.Equal("grok build", command.Agent);
        Assert.Equal("high", command.Thinking);
        Assert.Equal(@"C:\work\Owl\MCPs\Owl", command.Repo);
        Assert.Equal("haz algo", command.PromptText);
        Assert.Equal("OwlAgents MCP", command.Title);
        Assert.False(command.Wait.Enabled);
    }

    // --provider y --model se retiraron de agent start: el error tiene que nombrar la bandera, en vez
    // de aceptarla en silencio y arrancar con un modelo que nadie catalogo.
    [Fact]
    public void StartRejectsTheRetiredProviderAndModelFlags()
    {
        Assert.Contains("--provider", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(
                ["agent", "start", "--provider", "grok", "--repo", @"C:\x", "--prompt", "x"])).Message);

        Assert.Contains("--model", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(
                ["agent", "start", "--agent", "grok build", "--model", "grok-4.6",
                 "--repo", @"C:\x", "--prompt", "x"])).Message);
    }

    [Fact]
    public void StartRequiresTheAgentFlag()
    {
        Assert.Contains("requires --agent", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent", "start", "--repo", @"C:\x", "--prompt", "x"])).Message);
    }

    [Fact]
    public void StartAcceptsAWorkspaceWithASubpath()
    {
        var command = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--workspace", "repos", "--path", "DEMO/CommonCore",
             "--prompt", "x"]));

        Assert.Equal("repos", command.WorkspaceId);
        Assert.Equal("DEMO/CommonCore", command.RelativePath);
        Assert.Null(command.Repo);
    }

    [Fact]
    public void StartRejectsWorkspaceAndRawPathTogether()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--workspace", "repos", "--repo", @"C:\x",
             "--prompt", "x"]));

        Assert.Contains("not both", exception.Message);
    }

    [Fact]
    public void StartRejectsAPathWithoutAWorkspace()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--path", "sub", "--prompt", "x"]));

        Assert.Contains("--path belongs to --workspace", exception.Message);
    }

    [Fact]
    public void StartWithoutADestinationIsRejected()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--prompt", "x"]));

        Assert.Contains("requires a destination", exception.Message);
    }

    // El preset aporta agente y prompt, asi que --agent y el prompt dejan de ser obligatorios. Que
    // el preset tenga prompt de verdad lo comprueba la API, no el parser.
    [Fact]
    public void StartAcceptsASessionConfigInsteadOfAgentAndPrompt()
    {
        var command = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--session-config", "Plan de ticket", "--repo", @"C:\x"]));

        Assert.Null(command.Agent);
        Assert.Equal("Plan de ticket", command.SessionConfig);
        Assert.Null(command.PromptText);
    }

    [Fact]
    public void StartKeepsBothTheAgentAndTheSessionConfigWhenBothAreGiven()
    {
        var command = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
        [
            "agent", "start", "--agent", "grok build", "--session-config", "7",
            "--repo", @"C:\x", "--prompt", "haz algo"
        ]));

        Assert.Equal("grok build", command.Agent);
        Assert.Equal("7", command.SessionConfig);
    }

    [Fact]
    public void StartWithoutAPromptIsRejected()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x"]));

        Assert.Contains("requires a prompt", exception.Message);
    }

    [Fact]
    public void StartAcceptsExactlyOnePromptSource()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x",
             "--prompt", "a", "--prompt-file", "b.md"]));

        Assert.Contains("only one prompt source", exception.Message);
    }

    // El parser NO lee el fichero: guarda la intencion y el runner la resuelve, para que este
    // contrato se pueda probar sin tocar el disco.
    [Fact]
    public void PromptFileAndPromptStdinAreRecordedAsIntent()
    {
        var file = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt-file", "brief.md"]));
        Assert.Equal("brief.md", file.PromptFile);
        Assert.Null(file.PromptText);

        var stdin = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt-stdin"]));
        Assert.True(stdin.PromptFromStdin);
    }

    [Fact]
    public void WaitWorksWithAndWithoutSeconds()
    {
        var bare = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x", "--wait"]));
        Assert.True(bare.Wait.Enabled);
        Assert.Null(bare.Wait.Seconds);

        var bounded = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x", "--wait", "120"]));
        Assert.True(bounded.Wait.Enabled);
        Assert.Equal(120, bounded.Wait.Seconds);
    }

    // --wait --json no debe comerse el --json como duracion.
    [Fact]
    public void WaitDoesNotSwallowTheFlagBehindIt()
    {
        var command = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x", "--wait", "--json"]));

        Assert.True(command.Wait.Enabled);
        Assert.Null(command.Wait.Seconds);
        Assert.True(command.Json);
    }

    [Fact]
    public void WaitOutsideItsBoundsIsRejected()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x", "--wait", "1"]));

        Assert.Contains("from 5 to 7200", exception.Message);
    }

    [Fact]
    public void RefTypeAndRefIdGoTogether()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x",
             "--ref-type", "ticket"]));

        Assert.Contains("go together", exception.Message);
    }

    [Fact]
    public void StartReadsTaskConflictPolicy()
    {
        var command = Assert.IsType<AgentStartCommand>(OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x",
             "--task-id", "T-13", "--on-conflict", "replace"]));

        Assert.Equal("T-13", command.TaskId);
        Assert.Equal("replace", command.OnConflict);
    }

    [Fact]
    public void ConflictPolicyRequiresTaskId()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x",
             "--on-conflict", "resume"]));

        Assert.Contains("requires --task-id", exception.Message);
    }

    [Fact]
    public void TaskIdCannotBeCombinedWithExternalReference()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "start", "--agent", "grok build", "--repo", @"C:\x", "--prompt", "x",
             "--task-id", "T-13", "--ref-type", "ticket", "--ref-id", "DEMO-13"]));

        Assert.Contains("cannot be combined", exception.Message);
    }

    [Fact]
    public void SendNeedsASessionAndExactlyOneMessageSource()
    {
        var command = Assert.IsType<AgentSendCommand>(OwlCommandLine.Parse(
            ["agent", "send", "--session", "s1", "--message", "sigue", "--kind", "steer", "--wait"]));
        Assert.Equal("s1", command.Session);
        Assert.Equal("sigue", command.MessageText);
        Assert.Equal("steer", command.Kind);
        Assert.True(command.Wait.Enabled);

        Assert.Contains("requires --session", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent", "send", "--message", "x"])).Message);

        Assert.Contains("requires a message", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent", "send", "--session", "s1"])).Message);
    }

    // Seguir la salida es esperar mostrandola: quien escribe --follow no deberia tener que anadir
    // tambien --wait.
    [Fact]
    public void FollowImpliesWaitingAndCannotBeCombinedWithJson()
    {
        var command = Assert.IsType<AgentOutputCommand>(OwlCommandLine.Parse(
            ["agent", "output", "--session", "s1", "--follow"]));
        Assert.True(command.Follow);
        Assert.True(command.Wait.Enabled);

        Assert.Contains("cannot be combined with --json", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent", "output", "--session", "s1", "--follow", "--json"])).Message);
    }

    [Fact]
    public void OutputReadsItsCursorAndLimits()
    {
        var command = Assert.IsType<AgentOutputCommand>(OwlCommandLine.Parse(
            ["agent", "output", "--session", "s1", "--after-seq", "42", "--max-lines", "10",
             "--stream", "tool", "--json"]));

        Assert.Equal(42, command.AfterSeq);
        Assert.Equal(10, command.MaxLines);
        Assert.Equal("tool", command.Stream);
        Assert.True(command.Json);
    }

    [Fact]
    public void NumericFlagsRejectRubbishInsteadOfDefaultingToZero()
    {
        var exception = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "output", "--session", "s1", "--after-seq", "pronto"]));

        Assert.Contains("--after-seq must be an integer", exception.Message);
    }

    [Fact]
    public void ReadOnlySubcommandsParseWithTheirOwnFlags()
    {
        Assert.IsType<AgentProvidersCommand>(OwlCommandLine.Parse(["agent", "providers"]));
        Assert.IsType<AgentWorkspacesCommand>(OwlCommandLine.Parse(["agent", "workspaces"]));

        var models = Assert.IsType<AgentModelsCommand>(OwlCommandLine.Parse(
            ["agent", "models", "--provider", "grok", "--json"]));
        Assert.Equal("grok", models.Provider);
        Assert.True(models.Json);

        var agentList = Assert.IsType<AgentListCommand>(OwlCommandLine.Parse(["agent", "list"]));
        Assert.True(agentList.IncludePrompts);
        Assert.False(Assert.IsType<AgentListCommand>(
            OwlCommandLine.Parse(["agent", "list", "--no-prompts", "--json"])).IncludePrompts);

        var sessionConfigs = Assert.IsType<AgentSessionConfigsCommand>(
            OwlCommandLine.Parse(["agent", "session-configs"]));
        Assert.False(sessionConfigs.DevOnly);
        var devConfigs = Assert.IsType<AgentSessionConfigsCommand>(
            OwlCommandLine.Parse(["agent", "session-configs", "--dev-only", "--json"]));
        Assert.True(devConfigs.DevOnly);
        Assert.True(devConfigs.Json);

        var prompts = Assert.IsType<AgentPromptsCommand>(OwlCommandLine.Parse(["agent", "prompts"]));
        Assert.Null(prompts.PromptId);
        Assert.False(prompts.IncludeValue);
        var onePrompt = Assert.IsType<AgentPromptsCommand>(OwlCommandLine.Parse(
            ["agent", "prompts", "--id", "7", "--with-value", "--json"]));
        Assert.Equal(7, onePrompt.PromptId);
        Assert.True(onePrompt.IncludeValue);
        Assert.True(onePrompt.Json);

        var promptCreate = Assert.IsType<AgentPromptCreateCommand>(OwlCommandLine.Parse(
            ["agent", "prompt-create", "--name", " demo_plan ", "--value", "Sigue el plan."]));
        Assert.Equal("demo_plan", promptCreate.Name);
        Assert.Equal("Sigue el plan.", promptCreate.ValueText);
        Assert.IsType<AgentPromptCreateCommand>(OwlCommandLine.Parse(
            ["agent", "prompt-create", "--name", "demo_plan", "--value-stdin"]));
        // El alta necesita texto, y solo una fuente.
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "prompt-create", "--name", "demo_plan"]));
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "prompt-create", "--name", "x", "--value", "a", "--value-file", "b"]));

        // La edicion admite solo el nombre: lo que no viaja conserva lo guardado.
        var rename = Assert.IsType<AgentPromptUpdateCommand>(OwlCommandLine.Parse(
            ["agent", "prompt-update", "--id", "3", "--name", "demo_code"]));
        Assert.Equal(3, rename.PromptId);
        Assert.Equal("demo_code", rename.Name);
        Assert.Null(rename.ValueText);
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(["agent", "prompt-update", "--id", "3"]));
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(["agent", "prompt-update", "--name", "x"]));

        var sessions = Assert.IsType<AgentSessionsCommand>(OwlCommandLine.Parse(
            ["agent", "sessions", "--include-completed", "--machine", "PRIMARY"]));
        Assert.True(sessions.IncludeCompleted);
        Assert.Equal("PRIMARY", sessions.MachineId);
        var page = Assert.IsType<AgentSessionsCommand>(OwlCommandLine.Parse(
            ["agent", "sessions", "--workspace", "owl", "--offset", "20", "--limit", "10", "--json"]));
        Assert.Equal("owl", page.WorkspaceId);
        Assert.Equal(20, page.Offset);
        Assert.Equal(10, page.Limit);
        Assert.False(page.IncludeContent);
        Assert.True(Assert.IsType<AgentSessionsCommand>(OwlCommandLine.Parse(
            ["agent", "sessions", "--limit", "5", "--with-content"])).IncludeContent);
        var legacy = Assert.IsType<AgentSessionsCommand>(OwlCommandLine.Parse(["agent", "sessions"]));
        Assert.Equal(0, legacy.Limit);
        var unassigned = Assert.IsType<AgentSessionsCommand>(OwlCommandLine.Parse(
            ["agent", "sessions", "--unassigned"]));
        Assert.True(unassigned.OnlyUnassigned);
        Assert.Equal(50, unassigned.Limit);
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "sessions", "--unassigned", "--workspace", "owl"]));

        var resumed = Assert.IsType<AgentSendCommand>(OwlCommandLine.Parse(
            ["agent", "resume", "--session", "same-owl-handle", "--message", "continue", "--json"]));
        Assert.True(resumed.ResumeOnly);
        Assert.Equal("turn", resumed.Kind);
        Assert.Equal("same-owl-handle", resumed.Session);
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["agent", "resume", "--session", "same", "--message", "continue", "--kind", "steer"]));
        var usage = Assert.IsType<AgentUsageCommand>(OwlCommandLine.Parse(
            ["agent", "usage", "--session", "s1", "--after-id", "3", "--limit", "5"]));
        Assert.Equal(3, usage.AfterId);
        Assert.Equal(5, usage.Limit);

        var files = Assert.IsType<AgentFilesCommand>(OwlCommandLine.Parse(
            ["agent", "files", "--session", "s1", "--after-seq", "7"]));
        Assert.Equal(7, files.AfterSeq);

        var stop = Assert.IsType<AgentStopCommand>(OwlCommandLine.Parse(
            ["agent", "stop", "--session", "s1"]));
        Assert.Equal("s1", stop.Session);

        var model = Assert.IsType<AgentModelCommand>(OwlCommandLine.Parse(
            ["agent", "model", "--session", "s1", "--model", "grok-4.6", "--thinking", "low"]));
        Assert.Equal("grok-4.6", model.Model);
        Assert.Equal("low", model.Thinking);
    }

    [Fact]
    public void ModelsRequiresItsProviderBecauseAModelNameIsNotUniqueWithoutOne()
    {
        Assert.Contains("requires --provider", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent", "models"])).Message);
    }

    [Fact]
    public void UnknownAgentSubcommandsAndFlagsAreRejected()
    {
        Assert.Contains("Unknown agent subcommand 'chat'", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent", "chat"])).Message);

        Assert.Contains("Unknown argument '--turbo'", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent", "providers", "--turbo"])).Message);
    }

    [Fact]
    public void AgentWithoutASubcommandListsTheOnesItHas()
    {
        Assert.Contains("Missing agent subcommand", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["agent"])).Message);
    }

    [Fact]
    public void TheTopLevelErrorMentionsTheOnlyCommand()
    {
        // Tras el corte, este CLI solo gobierna agentes: los comandos de ticket viven en the issue tracker.
        Assert.Contains("Expected: agent", Assert.Throws<ArgumentException>(
            () => OwlCommandLine.Parse(["nope"])).Message);
    }

    [Fact]
    public void AgentHelpIsHelp()
    {
        Assert.IsType<HelpCommand>(OwlCommandLine.Parse(["agent", "--help"]));
    }
}
