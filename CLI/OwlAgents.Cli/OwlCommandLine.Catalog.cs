using OwlAgents.Core.Models;
using System.Globalization;

namespace OwlAgents.Cli;

public static partial class OwlCommandLine
{
    private static OwlCommand ParseAgentProviders(IReadOnlyList<string> args)
    {
        var command = new AgentProvidersCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (Flag(argument) == "--json")
            {
                command = command with { Json = true };
                continue;
            }

            throw UnknownArgument(argument, "agent providers");
        }

        return command;
    }

    private static OwlCommand ParseAgentWorkspaces(IReadOnlyList<string> args)
    {
        var command = new AgentWorkspacesCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (Flag(argument) == "--json")
            {
                command = command with { Json = true };
                continue;
            }

            throw UnknownArgument(argument, "agent workspaces");
        }

        return command;
    }

    private static OwlCommand ParseAgentMachines(IReadOnlyList<string> args)
    {
        var command = new AgentMachinesCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (Flag(argument) == "--json")
            {
                command = command with { Json = true };
                continue;
            }

            throw UnknownArgument(argument, "agent machines");
        }

        return command;
    }

    private static OwlCommand ParseAgentModels(IReadOnlyList<string> args)
    {
        string? provider = null;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--provider":
                    provider = ReadValue(args, ref index, "--provider");
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent models");
            }
        }

        if (string.IsNullOrWhiteSpace(provider))
        {
            throw new ArgumentException("agent models requires --provider <clave>.");
        }

        return new AgentModelsCommand { Provider = provider.Trim(), Json = json };
    }

    private static OwlCommand ParseAgentList(IReadOnlyList<string> args)
    {
        var command = new AgentListCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--no-prompts":
                    command = command with { IncludePrompts = false };
                    break;
                case "--json":
                    command = command with { Json = true };
                    break;
                default:
                    throw UnknownArgument(argument, "agent list");
            }
        }

        return command;
    }

    private static OwlCommand ParseAgentSessionConfigs(IReadOnlyList<string> args)
    {
        var command = new AgentSessionConfigsCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--dev-only":
                    command = command with { DevOnly = true };
                    break;
                case "--json":
                    command = command with { Json = true };
                    break;
                default:
                    throw UnknownArgument(argument, "agent session-configs");
            }
        }

        return command;
    }

    private static OwlCommand ParseAgentPrompts(IReadOnlyList<string> args)
    {
        var command = new AgentPromptsCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--id":
                    command = command with { PromptId = (int)ReadLong(args, ref index, "--id", 1, int.MaxValue) };
                    break;
                case "--with-value":
                    command = command with { IncludeValue = true };
                    break;
                case "--json":
                    command = command with { Json = true };
                    break;
                default:
                    throw UnknownArgument(argument, "agent prompts");
            }
        }

        return command;
    }

    private static OwlCommand ParseAgentPromptCreate(IReadOnlyList<string> args)
    {
        string? name = null;
        string? value = null;
        string? valueFile = null;
        var valueStdin = false;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--name":
                    name = ReadValue(args, ref index, "--name");
                    break;
                case "--value":
                    value = ReadValue(args, ref index, "--value");
                    break;
                case "--value-file":
                    valueFile = ReadValue(args, ref index, "--value-file");
                    break;
                case "--value-stdin":
                    valueStdin = true;
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent prompt-create");
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("agent prompt-create requires --name <texto>.");
        }

        RequireOneValueSource(value, valueFile, valueStdin, "agent prompt-create", required: true);

        return new AgentPromptCreateCommand
        {
            Name = name.Trim(),
            ValueText = value,
            ValueFile = valueFile?.Trim(),
            ValueFromStdin = valueStdin,
            Json = json
        };
    }

    private static OwlCommand ParseAgentPromptUpdate(IReadOnlyList<string> args)
    {
        int? promptId = null;
        string? name = null;
        string? value = null;
        string? valueFile = null;
        var valueStdin = false;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--id":
                    promptId = (int)ReadLong(args, ref index, "--id", 1, int.MaxValue);
                    break;
                case "--name":
                    name = ReadValue(args, ref index, "--name");
                    break;
                case "--value":
                    value = ReadValue(args, ref index, "--value");
                    break;
                case "--value-file":
                    valueFile = ReadValue(args, ref index, "--value-file");
                    break;
                case "--value-stdin":
                    valueStdin = true;
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent prompt-update");
            }
        }

        if (promptId is null)
        {
            throw new ArgumentException("agent prompt-update requires --id <n>.");
        }

        var hasValue = RequireOneValueSource(value, valueFile, valueStdin, "agent prompt-update", required: false);
        if (name is null && !hasValue)
        {
            throw new ArgumentException("agent prompt-update needs --name, a value source, or both.");
        }

        return new AgentPromptUpdateCommand
        {
            PromptId = promptId.Value,
            Name = name?.Trim(),
            ValueText = value,
            ValueFile = valueFile?.Trim(),
            ValueFromStdin = valueStdin,
            Json = json
        };
    }

    /// <summary>
    /// El texto de un prompt entra por una sola via. Devuelve si venia alguna, para que la edicion
    /// pueda pedir "nombre, texto o los dos" sin repetir el recuento.
    /// </summary>
    private static bool RequireOneValueSource(
        string? value, string? file, bool stdin, string command, bool required)
    {
        var sources = new[] { value is not null, file is not null, stdin }.Count(set => set);
        if (sources > 1)
        {
            throw new ArgumentException(
                $"{command} accepts only one value source: --value, --value-file or --value-stdin.");
        }

        if (sources == 0 && required)
        {
            throw new ArgumentException(
                $"{command} requires the prompt text: --value <texto>, --value-file <ruta> or --value-stdin.");
        }

        return sources == 1;
    }

    private static OwlCommand ParseAgentSessions(IReadOnlyList<string> args)
    {
        var command = new AgentSessionsCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--include-completed":
                    command = command with { IncludeCompleted = true };
                    break;
                case "--machine":
                    command = command with { MachineId = ReadValue(args, ref index, "--machine").Trim() };
                    break;
                case "--workspace":
                    command = command with { WorkspaceId = ReadValue(args, ref index, "--workspace").Trim() };
                    break;
                case "--unassigned":
                    command = command with { OnlyUnassigned = true };
                    break;
                case "--with-content":
                    command = command with { IncludeContent = true };
                    break;
                case "--limit":
                    command = command with { Limit = (int)ReadLong(args, ref index, "--limit", 1, 200) };
                    break;
                case "--offset":
                    command = command with { Offset = (int)ReadLong(args, ref index, "--offset", 0, 1_000_000) };
                    break;
                case "--json":
                    command = command with { Json = true };
                    break;
                default:
                    throw UnknownArgument(argument, "agent sessions");
            }
        }

        if (command.OnlyUnassigned && command.WorkspaceId is not null)
            throw new ArgumentException("--unassigned cannot be combined with --workspace.");
        // Plain CLI sessions is backward compatible (unpaged). A filtered search
        // defaults to 50 rows rather than silently fetching every historical session.
        if (command.Limit == 0 && (command.WorkspaceId is not null || command.OnlyUnassigned || command.Offset > 0))
            command = command with { Limit = 50 };
        return command;
    }
}
