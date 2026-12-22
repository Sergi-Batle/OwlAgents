using System.Text.Json;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Core.Services.Agents.Todos;

/// <summary>
/// Lee el envelope de <c>@juicesharp/rpiv-todo</c> 2.13.9. Solo un <c>details</c> con
/// <c>tasks</c> array y <c>nextId</c> numérico es snapshot. Los args no se usan.
/// </summary>
public static class PiRpivTodoExtractor
{
    public const string ToolName = "todo";

    public static bool Matches(string? toolName)
        => string.Equals(toolName?.Trim(), ToolName, StringComparison.OrdinalIgnoreCase);

    public static AgentTodoSnapshot? Extract(string? resultJson, DateTime? updatedAt = null)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            if (!doc.RootElement.TryGetProperty("details", out var details) || !IsTaskDetails(details))
                return null;
            var items = ReadItems(details);
            var at = updatedAt ?? DateTime.UtcNow;
            return new AgentTodoSnapshot
            {
                Source = "live",
                UpdatedAt = at,
                IsPartial = false,
                Items = items,
                Summary = AgentTodoSummaryBuilder.Build(items, version: 0, isPartial: false, at, compact: false)
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static AgentTodoSnapshot? FromDetails(JsonElement details, DateTime? updatedAt = null)
    {
        if (!IsTaskDetails(details)) return null;
        var items = ReadItems(details);
        var at = updatedAt ?? DateTime.UtcNow;
        return new AgentTodoSnapshot
        {
            Source = "transcript",
            UpdatedAt = at,
            IsPartial = false,
            Items = items,
            Summary = AgentTodoSummaryBuilder.Build(items, version: 0, isPartial: false, at, compact: false)
        };
    }

    public static bool IsTaskDetails(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        if (!value.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
            return false;
        return value.TryGetProperty("nextId", out var nextId) && nextId.ValueKind == JsonValueKind.Number;
    }

    public static string NormalizeStatus(string? status)
    {
        var value = (status ?? "").Trim().Replace('-', '_').ToLowerInvariant();
        return value is "pending" or "in_progress" or "completed" or "deleted" ? value : "";
    }

    private static List<AgentTodoItem> ReadItems(JsonElement details)
    {
        var items = new List<AgentTodoItem>();
        foreach (var task in details.GetProperty("tasks").EnumerateArray())
        {
            if (task.ValueKind != JsonValueKind.Object || !TryId(task, out var id)) continue;
            items.Add(new AgentTodoItem
            {
                Id = id,
                Subject = ReadString(task, "subject") ?? "",
                ActiveForm = ReadString(task, "activeForm"),
                Status = NormalizeStatus(ReadString(task, "status")),
                BlockedBy = ReadBlockedBy(task),
                Owner = ReadString(task, "owner")
            });
        }
        return items;
    }

    private static bool TryId(JsonElement task, out string id)
    {
        id = "";
        if (!task.TryGetProperty("id", out var value)) return false;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            id = number.ToString();
            return true;
        }
        if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
        {
            id = value.GetString()!.Trim();
            return true;
        }
        return false;
    }

    private static List<string>? ReadBlockedBy(JsonElement task)
    {
        if (!task.TryGetProperty("blockedBy", out var value) || value.ValueKind != JsonValueKind.Array)
            return null;
        var ids = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var number))
                ids.Add(number.ToString());
            else if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                ids.Add(item.GetString()!.Trim());
        }
        return ids.Count == 0 ? null : ids;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
