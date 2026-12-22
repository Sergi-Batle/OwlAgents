using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Core.Services.Agents.Todos;

public static class AgentTodoSummaryBuilder
{
    public const int DetailActiveTextMax = 120;
    public const int ListActiveTextMax = 80;

    public static AgentTodoSummary Build(IReadOnlyList<AgentTodoItem>? items, long version, bool isPartial,
        DateTime? updatedAt, bool compact)
    {
        var pending = 0;
        var inProgress = 0;
        var completed = 0;
        string? active = null;
        if (items is not null)
        {
            foreach (var item in items)
            {
                var status = PiRpivTodoExtractor.NormalizeStatus(item.Status);
                if (status == "deleted") continue;
                if (status == "pending") pending++;
                else if (status == "in_progress")
                {
                    inProgress++;
                    active ??= FirstText(item.ActiveForm, item.Subject);
                }
                else if (status == "completed") completed++;
            }
        }

        var max = compact ? ListActiveTextMax : DetailActiveTextMax;
        if (inProgress == 0 || compact && inProgress == 0) active = null;
        else if (active is { Length: > 0 } && active.Length > max) active = active[..max];
        if (compact && inProgress == 0) active = null;

        return new AgentTodoSummary
        {
            Version = version,
            Total = pending + inProgress + completed,
            Pending = pending,
            InProgress = inProgress,
            Completed = completed,
            ActiveText = inProgress > 0 ? active : null,
            IsPartial = isPartial,
            UpdatedAt = compact ? null : updatedAt
        };
    }

    public static AgentTodoSummary Compact(AgentTodoSummary summary)
    {
        var active = summary.InProgress > 0 ? summary.ActiveText : null;
        if (active is { Length: > ListActiveTextMax }) active = active[..ListActiveTextMax];
        return new AgentTodoSummary
        {
            Version = summary.Version,
            Total = summary.Total,
            Pending = summary.Pending,
            InProgress = summary.InProgress,
            Completed = summary.Completed,
            ActiveText = active,
            IsPartial = summary.IsPartial,
            UpdatedAt = null
        };
    }

    private static string? FirstText(string? activeForm, string? subject)
    {
        var text = string.IsNullOrWhiteSpace(activeForm) ? subject : activeForm;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
