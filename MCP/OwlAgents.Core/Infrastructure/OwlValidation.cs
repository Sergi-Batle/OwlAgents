using System.Text.RegularExpressions;

namespace OwlAgents.Core.Infrastructure;

public static partial class OwlValidation
{
    [GeneratedRegex(@"^TASK-\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TicketRegex();

    /// <summary>Ticket code used to write scope: always canonical TASK-n.</summary>
    public static string NormalizeTicket(string ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket) || !TicketRegex().IsMatch(ticket.Trim()))
        {
            throw new ArgumentException($"Invalid ticket '{ticket}'. Expected TASK-<number>.", nameof(ticket));
        }

        return ticket.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Ticket filter of a read: matched against <c>owl.Ticket.Name</c> or <c>ExternalIssue</c>, so it is not
    /// forced to TASK-n. A ticket created by hand can carry any name and still has to be findable.
    /// </summary>
    public static string NormalizeTicketFilter(string ticket)
    {
        var trimmed = (ticket ?? "").Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Ticket filter cannot be empty.", nameof(ticket));
        }

        if (trimmed.Length > 200)
        {
            throw new ArgumentException($"Ticket filter '{trimmed}' is too long.", nameof(ticket));
        }

        return trimmed;
    }
}
