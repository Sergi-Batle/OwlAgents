using System.Text.RegularExpressions;

namespace OwlAgents.Core.Audit;

internal static class AuditTickets
{
    // Boundaries keep TASK-909 from matching TASK-9090 or an embedded identifier.
    private static readonly Regex Id = new(@"(?<![A-Za-z0-9])TASK-[0-9]+(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static bool IsValid(string ticket) => Id.Match(ticket) is { Success: true } match && match.Length == ticket.Length;

    public static IEnumerable<string> In(string text) => Id.Matches(text).Select(m => m.Value.ToUpperInvariant()).Distinct(StringComparer.Ordinal);

    public static bool Matches(string ticket, string text) =>
        In(text).Contains(ticket.ToUpperInvariant(), StringComparer.Ordinal);
}
