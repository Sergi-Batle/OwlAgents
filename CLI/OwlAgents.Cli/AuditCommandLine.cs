using OwlAgents.Core.Audit;
using System.Globalization;

namespace OwlAgents.Cli;

internal static class AuditCommandLine
{
    public static OwlCommand Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 1 || args[1] is "help" or "--help" or "-h") return new HelpCommand();
        var operation = args[1].ToLowerInvariant();
        if (operation is not ("sessions" or "show" or "search" or "stats"))
            throw new ArgumentException("Unknown audit command. Expected: sessions, show, search, stats.");
        var f = new AuditFilter { Limit = operation == "show" ? 200 : 100 };
        var json = false;
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i].ToLowerInvariant();
            if (!flags.Add(flag)) throw new ArgumentException($"Duplicate audit flag '{flag}'.");
            string Value()
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1]))
                    throw new ArgumentException($"{flag} requires a value.");
                return args[++i];
            }
            int Number()
            {
                if (!int.TryParse(Value(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                    throw new ArgumentException($"{flag} requires an integer.");
                return n;
            }
            if (operation == "show" && flag is not ("--session" or "--limit" or "--offset" or "--json"))
                throw new ArgumentException($"Unknown argument '{flag}' for audit show.");
            if (operation == "stats" && flag is "--limit" or "--offset")
                throw new ArgumentException($"{flag} applies to audit pages, not stats.");
            f = flag switch
            {
                "--provider" => f with { Provider = Value().ToLowerInvariant() },
                "--session" => f with { Session = Value() },
                "--owl-managed" => f with { OwlManaged = true },
                "--internal-session-id" => f with { InternalSessionId = Value() },
                "--cwd" => f with { Cwd = Value() },
                "--tool" => f with { Tool = Value() },
                "--skill" => f with { Skill = Value() },
                "--ticket" => f with { Ticket = Value() },
                "--text" => f with { Text = Value() },
                "--from" => f with { From = AuditFilter.ParseDate(Value()) },
                "--to" => f with { To = AuditFilter.ParseDate(Value()) },
                "--failures-only" => f with { FailuresOnly = true },
                "--confidence" => f with { Confidence = Value().ToLowerInvariant() },
                "--limit" => f with { Limit = Number() },
                "--offset" => f with { Offset = Number() },
                "--json" => f,
                _ => throw new ArgumentException($"Unknown argument '{flag}' for audit {operation}.")
            };
            if (flag == "--json") json = true;
        }
        if (operation == "show" && string.IsNullOrWhiteSpace(f.Session))
            throw new ArgumentException("audit show requires --session <id>.");
        return new AuditCommand { Operation = operation, Filter = f.Validate(), Json = json };
    }
}
