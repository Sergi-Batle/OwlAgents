using OwlAgents.Core.Models;
using System.Globalization;

namespace OwlAgents.Cli;

public static partial class OwlCommandLine
{
    private static OwlCommand ParseMcpProfile(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 1)
        {
            throw new ArgumentException("Missing mcp-profile subcommand. Expected: list, status, apply.");
        }

        var subcommand = arguments[1].Trim();
        if (IsHelp(subcommand))
        {
            return new HelpCommand();
        }

        var rest = arguments.Skip(2).ToArray();
        return subcommand.ToLowerInvariant() switch
        {
            "list" => ParseMcpProfileList(rest),
            "status" => ParseMcpProfileStatus(rest),
            "apply" => ParseMcpProfileApply(rest),
            _ => throw new ArgumentException(
                $"Unknown mcp-profile subcommand '{subcommand}'. Expected: list, status, apply.")
        };
    }

    private static OwlCommand ParseMcpProfileList(IReadOnlyList<string> args)
    {
        var command = new McpProfileListCommand();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--json":
                    command = command with { Json = true };
                    continue;
                case "--client":
                    command = command with { Clients = [.. command.Clients, ReadClient(args, ref index)] };
                    continue;
                default:
                    throw UnknownArgument(argument, "mcp-profile list");
            }
        }

        return command;
    }

    private static OwlCommand ParseMcpProfileStatus(IReadOnlyList<string> args)
    {
        string? profile = null;
        var clients = new List<string>();
        var json = false;
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--profile":
                    profile = ReadValue(args, ref index, "--profile");
                    continue;
                case "--client":
                    clients.Add(ReadClient(args, ref index));
                    continue;
                case "--json":
                    json = true;
                    continue;
                default:
                    throw UnknownArgument(argument, "mcp-profile status");
            }
        }

        if (string.IsNullOrWhiteSpace(profile))
        {
            throw new ArgumentException("mcp-profile status requires --profile <nombre>.");
        }

        return new McpProfileStatusCommand { Profile = profile.Trim(), Clients = clients, Json = json };
    }

    private static OwlCommand ParseMcpProfileApply(IReadOnlyList<string> args)
    {
        string? profile = null;
        var clients = new List<string>();
        var dryRun = false;
        var json = false;
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--profile":
                    profile = ReadValue(args, ref index, "--profile");
                    continue;
                case "--client":
                    clients.Add(ReadClient(args, ref index));
                    continue;
                case "--dry-run":
                    dryRun = true;
                    continue;
                case "--json":
                    json = true;
                    continue;
                default:
                    throw UnknownArgument(argument, "mcp-profile apply");
            }
        }

        if (string.IsNullOrWhiteSpace(profile))
        {
            throw new ArgumentException("mcp-profile apply requires --profile <nombre>.");
        }

        return new McpProfileApplyCommand
        {
            Profile = profile.Trim(),
            Clients = clients,
            DryRun = dryRun,
            Json = json
        };
    }

    /// <summary>
    /// El cliente se valida aqui y no en el servicio: un typo en --client tiene que salir como error
    /// de linea de comandos (exit 2), no como fallo de la operacion.
    /// </summary>
    private static string ReadClient(IReadOnlyList<string> args, ref int index)
    {
        var raw = ReadValue(args, ref index, "--client").Trim().ToLowerInvariant();
        if (!McpProfileClients.All.Contains(raw))
        {
            throw new ArgumentException(
                $"--client must be one of {string.Join(", ", McpProfileClients.All)}. Got '{raw}'.");
        }

        return raw;
    }

    /// <summary>
    /// Las dos formas de decir donde corre el agente son excluyentes: un workspace del catalogo o
    /// una ruta libre. Rechazarlo aqui evita mandar a la API una peticion que no puede cumplir las
    /// dos cosas a la vez.
    /// </summary>
}
