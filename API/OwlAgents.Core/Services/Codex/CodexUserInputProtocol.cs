using System.Text.Json;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Core.Services.Codex;

/// <summary>
/// <c>item/tool/requestUserInput</c> del app-server. La respuesta conserva el id JSON-RPC y el mapa
/// <c>answers[questionId] = { answers: string[] }</c> del protocolo v2. No se autocontesta vacio.
/// </summary>
public static class CodexUserInputProtocol
{
    public const string Method = "item/tool/requestUserInput";

    public static CodexUserInputRequest? Parse(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return null;
        if (!string.Equals(ReadString(message, "method"), Method, StringComparison.Ordinal)) return null;
        if (!message.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number ||
            !idElement.TryGetInt64(out var id)) return null;
        if (!message.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            return null;
        var questions = new List<CodexUserInputQuestion>();
        if (parameters.TryGetProperty("questions", out var raw) && raw.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in raw.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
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
                var questionId = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(questionId)) continue;
                questions.Add(new CodexUserInputQuestion(
                    questionId,
                    ReadString(item, "header"),
                    ReadString(item, "question") ?? questionId,
                    ReadBool(item, "isOther"),
                    ReadBool(item, "isSecret"),
                    options));
            }
        }
        return new CodexUserInputRequest(
            id,
            ReadString(parameters, "threadId"),
            ReadString(parameters, "turnId"),
            ReadString(parameters, "itemId"),
            questions);
    }

    public static AgentQuestionRegistration ToRegistration(string internalSessionId, CodexUserInputRequest request) =>
        new()
        {
            InternalSessionId = internalSessionId,
            Provider = "codex",
            CorrelationId = request.Id.ToString(),
            Method = Method,
            ThreadId = request.ThreadId,
            TurnId = request.TurnId,
            ItemId = request.ItemId,
            Questions = request.Questions.Select(question => new AgentQuestionItemData
            {
                QuestionId = question.Id,
                Question = question.Question,
                Header = question.Header,
                MultiSelect = true,
                AllowFreeform = question.IsOther || question.Options.Count == 0,
                Secret = question.IsSecret,
                Options = question.Options.ToList()
            }).ToList()
        };

    public static IReadOnlyDictionary<string, string[]> ToAnswerMap(CodexUserInputRequest request, AgentQuestionDelivery delivery)
    {
        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var question in request.Questions)
        {
            var answer = delivery.Answers.FirstOrDefault(item => item.QuestionId == question.Id);
            if (answer is null)
            {
                map[question.Id] = [];
                continue;
            }
            if (!string.IsNullOrWhiteSpace(answer.Text) &&
                (answer.Selected.Count == 0 || answer.Selected.Any(AgentQuestionCoordinator.IsFreeformSentinel)))
            {
                map[question.Id] = [answer.Text];
                continue;
            }
            map[question.Id] = answer.Selected.Count > 0 ? [.. answer.Selected] : answer.Text is null ? [] : [answer.Text];
        }
        return map;
    }

    public static string BuildResult(long id, IReadOnlyDictionary<string, string[]> answers)
    {
        var mapped = new Dictionary<string, object>();
        foreach (var pair in answers)
            mapped[pair.Key] = new Dictionary<string, object> { ["answers"] = pair.Value };
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = id,
            ["result"] = new Dictionary<string, object> { ["answers"] = mapped }
        });
    }

    public static string BuildError(long id, string message) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = id,
            ["error"] = new Dictionary<string, object>
            {
                ["code"] = -32001,
                ["message"] = string.IsNullOrWhiteSpace(message) ? "User cancelled the question" : message
            }
        });

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

public sealed record CodexUserInputQuestion(
    string Id,
    string? Header,
    string Question,
    bool IsOther,
    bool IsSecret,
    IReadOnlyList<AgentQuestionOptionData> Options);

public sealed record CodexUserInputRequest(
    long Id,
    string? ThreadId,
    string? TurnId,
    string? ItemId,
    IReadOnlyList<CodexUserInputQuestion> Questions);
