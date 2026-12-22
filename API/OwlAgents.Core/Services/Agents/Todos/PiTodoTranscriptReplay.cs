using System.Text.Json;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Core.Services.Agents.Todos;

/// <summary>
/// Puerto de <c>replayFromBranch</c> de rpiv-todo 2.13.9. La rama activa va de la ultima entrada
/// valida a la raiz por <c>parentId</c>. Si hay una custom entry <c>rpiv-todo-state</c>, gana
/// sobre cualquier <c>toolResult</c>.
/// </summary>
public static class PiTodoTranscriptReplay
{
    public const string StateEntryType = "rpiv-todo-state";

    public sealed record ReplayHit(AgentTodoSnapshot Snapshot, int LineOrdinal, string SourceKind);

    public static ReplayHit? Replay(IEnumerable<string> lines)
    {
        var entries = new List<Entry>();
        var lineNo = 0;
        foreach (var line in lines)
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                entries.Add(new Entry(
                    lineNo,
                    ReadString(root, "id"),
                    ReadString(root, "parentId"),
                    root.Clone()));
            }
            catch (JsonException)
            {
                // Una linea corrupta no rompe el resto del fichero.
            }
            finally
            {
                doc?.Dispose();
            }
        }
        if (entries.Count == 0) return null;

        AgentTodoSnapshot? fromCustom = null;
        var customLine = 0;
        AgentTodoSnapshot? fromTool = null;
        var toolLine = 0;
        foreach (var entry in ActiveBranch(entries))
        {
            var type = ReadString(entry.Element, "type");
            if (type == "custom"
                && string.Equals(ReadString(entry.Element, "customType"), StateEntryType, StringComparison.Ordinal)
                && entry.Element.TryGetProperty("data", out var data))
            {
                var snapshot = PiRpivTodoExtractor.FromDetails(data);
                if (snapshot is null) continue;
                fromCustom = snapshot;
                customLine = entry.Line;
                continue;
            }
            if (type != "message" || !entry.Element.TryGetProperty("message", out var message)) continue;
            if (!string.Equals(ReadString(message, "role"), "toolResult", StringComparison.Ordinal)) continue;
            if (!string.Equals(ReadString(message, "toolName"), PiRpivTodoExtractor.ToolName, StringComparison.Ordinal))
                continue;
            if (!message.TryGetProperty("details", out var details)) continue;
            var toolSnapshot = PiRpivTodoExtractor.FromDetails(details);
            if (toolSnapshot is null) continue;
            fromTool = toolSnapshot;
            toolLine = entry.Line;
        }

        if (fromCustom is not null)
            return Finish(fromCustom, customLine, "custom");
        return fromTool is null ? null : Finish(fromTool, toolLine, "toolResult");
    }

    private static ReplayHit Finish(AgentTodoSnapshot snapshot, int line, string kind)
    {
        snapshot.Source = "transcript";
        snapshot.Version = -line;
        snapshot.Summary = AgentTodoSummaryBuilder.Build(
            snapshot.Items, snapshot.Version, snapshot.IsPartial, snapshot.UpdatedAt, compact: false);
        return new ReplayHit(snapshot, line, kind);
    }

    private static List<Entry> ActiveBranch(List<Entry> entries)
    {
        var byId = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (!string.IsNullOrEmpty(entry.Id))
                byId[entry.Id] = entry;

        var branch = new List<Entry>();
        var seen = new HashSet<int>();
        var current = entries[^1];
        while (seen.Add(current.Line))
        {
            branch.Add(current);
            if (string.IsNullOrEmpty(current.ParentId) || !byId.TryGetValue(current.ParentId, out var parent))
                break;
            current = parent;
        }
        branch.Reverse();
        return branch;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record Entry(int Line, string? Id, string? ParentId, JsonElement Element);
}
