using System.Text.Json;
using System.Text.Json.Nodes;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Core.Services.Claude;

/// <summary>
/// Transporte stream-json <c>control_request</c>/<c>control_response</c> que usa el Agent SDK para
/// <c>can_use_tool</c>. AskUserQuestion se responde con <c>updatedInput.answers</c>. El resto de
/// herramientas se permite al momento, sin convertirlas en preguntas ni cambiar el modo de permisos.
/// </summary>
public static class ClaudeControlProtocol
{
    public const string AskUserQuestionTool = "AskUserQuestion";

    public static ClaudeControlRequest? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!string.Equals(ReadString(root, "type"), "control_request", StringComparison.Ordinal))
                return null;
            var requestId = ReadString(root, "request_id");
            if (string.IsNullOrWhiteSpace(requestId) ||
                !root.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.Object)
                return null;
            var subtype = ReadString(request, "subtype") ?? "";
            var toolName = ReadString(request, "tool_name");
            var toolUseId = ReadString(request, "tool_use_id");
            JsonElement input = default;
            if (request.TryGetProperty("input", out var rawInput)) input = rawInput.Clone();
            return new ClaudeControlRequest(requestId, subtype, toolName, toolUseId, input);
        }
        catch (JsonException) { return null; }
    }

    public static bool IsAskUserQuestion(ClaudeControlRequest request) =>
        string.Equals(request.Subtype, "can_use_tool", StringComparison.Ordinal) &&
        string.Equals(request.ToolName, AskUserQuestionTool, StringComparison.OrdinalIgnoreCase);

    public static bool IsPermissionRequest(ClaudeControlRequest request) =>
        string.Equals(request.Subtype, "can_use_tool", StringComparison.Ordinal);

    public static AgentQuestionRegistration ToRegistration(string internalSessionId, ClaudeControlRequest request)
    {
        var questions = new List<AgentQuestionItemData>();
        if (request.Input.ValueKind == JsonValueKind.Object &&
            request.Input.TryGetProperty("questions", out var raw) && raw.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in raw.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var text = ReadString(item, "question") ?? $"Question {index + 1}";
                var options = new List<AgentQuestionOptionData>();
                if (item.TryGetProperty("options", out var optionArray) && optionArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var option in optionArray.EnumerateArray())
                    {
                        if (option.ValueKind != JsonValueKind.Object) continue;
                        var label = ReadString(option, "label");
                        if (string.IsNullOrWhiteSpace(label)) continue;
                        options.Add(new AgentQuestionOptionData
                        {
                            Label = label,
                            Description = ReadString(option, "description")
                        });
                    }
                }
                questions.Add(new AgentQuestionItemData
                {
                    QuestionId = "q" + index,
                    Question = text,
                    Header = ReadString(item, "header"),
                    MultiSelect = item.TryGetProperty("multiSelect", out var multi) && multi.ValueKind == JsonValueKind.True,
                    AllowFreeform = true,
                    Options = options
                });
                index++;
            }
        }
        if (questions.Count == 0)
        {
            questions.Add(new AgentQuestionItemData
            {
                QuestionId = "q0",
                Question = "AskUserQuestion",
                AllowFreeform = true
            });
        }
        return new AgentQuestionRegistration
        {
            InternalSessionId = internalSessionId,
            Provider = "claude",
            CorrelationId = request.RequestId,
            Method = "can_use_tool",
            ToolUseId = request.ToolUseId,
            Questions = questions
        };
    }

    public static string BuildAskResponse(ClaudeControlRequest request, AgentQuestionDelivery delivery)
    {
        if (delivery.Kind == AgentQuestionDeliveryKind.Cancel)
            return BuildDeny(request.RequestId, "User skipped the question");
        var updated = request.Input.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(request.Input.GetRawText())!.AsObject()
            : new JsonObject();
        var answers = new JsonObject();
        var source = updated["questions"] as JsonArray;
        for (var i = 0; i < delivery.Answers.Count; i++)
        {
            var answer = delivery.Answers[i];
            var key = QuestionKey(source, i, answer.QuestionId);
            answers[key] = FormatAnswer(answer);
        }
        updated["answers"] = answers;
        return BuildAllow(request.RequestId, updated);
    }

    public static string BuildAllowOriginal(ClaudeControlRequest request)
    {
        var updated = request.Input.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? JsonNode.Parse(request.Input.GetRawText())!
            : new JsonObject();
        return BuildAllow(request.RequestId, updated);
    }

    public static string BuildDeny(string requestId, string message)
    {
        var root = new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = requestId,
                ["response"] = new JsonObject
                {
                    ["behavior"] = "deny",
                    ["message"] = message
                }
            }
        };
        return root.ToJsonString();
    }

    private static string BuildAllow(string requestId, JsonNode updatedInput)
    {
        var root = new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = requestId,
                ["response"] = new JsonObject
                {
                    ["behavior"] = "allow",
                    ["updatedInput"] = updatedInput
                }
            }
        };
        return root.ToJsonString();
    }

    private static string QuestionKey(JsonArray? questions, int index, string fallback)
    {
        if (questions is not null && index < questions.Count && questions[index] is JsonObject item &&
            item["question"]?.GetValue<string>() is { Length: > 0 } text)
            return text;
        return fallback;
    }

    private static string FormatAnswer(AgentQuestionAnswerData answer)
    {
        if (answer.Selected.Count == 0) return answer.Text ?? "";
        if (answer.Selected.Count == 1 && !AgentQuestionCoordinator.IsFreeformSentinel(answer.Selected[0]))
            return answer.Selected[0];
        if (answer.Selected.All(AgentQuestionCoordinator.IsFreeformSentinel)) return answer.Text ?? "";
        return string.Join(", ", answer.Selected.Where(label => !AgentQuestionCoordinator.IsFreeformSentinel(label)));
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

public sealed record ClaudeControlRequest(
    string RequestId,
    string Subtype,
    string? ToolName,
    string? ToolUseId,
    JsonElement Input);
