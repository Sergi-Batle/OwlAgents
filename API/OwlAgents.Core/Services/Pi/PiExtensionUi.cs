using System.Text.Json;
using System.Text.RegularExpressions;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Core.Services.Pi;

/// <summary>
/// Dialogos RPC de Pi (<c>extension_ui_request</c> / <c>extension_ui_response</c>) y la secuencia
/// de <c>@juicesharp/rpiv-ask-user-question</c>: un select por pregunta, "Type something." abre un
/// input, y el multi-select es un input de indices. El id de la respuesta es el de la peticion.
/// </summary>
public static class PiExtensionUi
{
    private static readonly Regex NumberedOption = new(
        @"^(?<n>\d+)\.\s+(?<label>.+?)\s+(?:—|-)\s+(?<desc>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SentinelOption = new(
        @"^(?<n>\d+)\.\s+Type something\.$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HeaderPrefix = new(
        @"^\[(?<header>[^\]]{1,16})\]\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsDialogMethod(string? method) =>
        method is "select" or "confirm" or "input" or "editor";

    public static PiExtensionUiRequest? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!string.Equals(ReadString(root, "type"), "extension_ui_request", StringComparison.Ordinal))
                return null;
            var id = ReadString(root, "id");
            var method = ReadString(root, "method");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(method)) return null;
            var options = new List<string>();
            if (root.TryGetProperty("options", out var raw) && raw.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in raw.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                        options.Add(text);
            }
            return new PiExtensionUiRequest(
                id, method, ReadString(root, "title"), ReadString(root, "message"),
                ReadString(root, "placeholder"), ReadString(root, "prefill"), options,
                IsDialogMethod(method), ReadInt(root, "timeout"));
        }
        catch (JsonException) { return null; }
    }

    public static string BuildResponse(string id, string? value = null, bool? confirmed = null, bool cancelled = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "extension_ui_response",
            ["id"] = id
        };
        if (cancelled) payload["cancelled"] = true;
        else if (confirmed is not null) payload["confirmed"] = confirmed.Value;
        else payload["value"] = value ?? "";
        return JsonSerializer.Serialize(payload);
    }

    public static AgentQuestionRegistration ToRegistration(string internalSessionId, PiExtensionUiRequest request)
    {
        var (header, question) = SplitTitle(request.Title);
        var item = request.Method switch
        {
            "confirm" => new AgentQuestionItemData
            {
                QuestionId = "q0",
                Question = string.IsNullOrWhiteSpace(question) ? request.Message ?? "Confirm?" : question,
                Header = header,
                AllowFreeform = false,
                Options =
                [
                    new AgentQuestionOptionData { Label = "Yes", Description = request.Message },
                    new AgentQuestionOptionData { Label = "No", Description = request.Message }
                ]
            },
            "select" => BuildSelect(request, header, question),
            "input" or "editor" => BuildInput(request, header, question),
            _ => new AgentQuestionItemData { QuestionId = "q0", Question = question, AllowFreeform = true }
        };
        return new AgentQuestionRegistration
        {
            InternalSessionId = internalSessionId,
            Provider = "pi",
            CorrelationId = request.Id,
            Method = request.Method,
            TimeoutMs = request.TimeoutMs,
            Questions = [item]
        };
    }

    /// <summary>
    /// Traduce la respuesta del padre al JSON nativo. Si eligio texto libre en un select de rpiv,
    /// la primera respuesta es la fila "Type something." y <see cref="PiNativeResponse.StashFreeform"/>
    /// se entrega en el input que el walker emite a continuacion, sin otra pregunta al padre.
    /// </summary>
    public static PiNativeResponse ToNative(PiExtensionUiRequest request, AgentQuestionDelivery delivery)
    {
        if (delivery.Kind == AgentQuestionDeliveryKind.Cancel)
            return new PiNativeResponse(BuildResponse(request.Id, cancelled: true), null, true);
        if (delivery.Kind != AgentQuestionDeliveryKind.Answer)
            return new PiNativeResponse("", null, true);

        var answer = delivery.Answers.FirstOrDefault();
        if (request.Method == "confirm")
        {
            var yes = answer?.Selected.Any(label => label.Equals("Yes", StringComparison.OrdinalIgnoreCase)) == true
                      || string.Equals(answer?.Text, "true", StringComparison.OrdinalIgnoreCase);
            return new PiNativeResponse(BuildResponse(request.Id, confirmed: yes), null, true);
        }

        if (request.Method == "select")
        {
            var chosen = answer?.Selected.FirstOrDefault();
            if (AgentQuestionCoordinator.IsFreeformSentinel(chosen) ||
                (string.IsNullOrWhiteSpace(chosen) && !string.IsNullOrWhiteSpace(answer?.Text)))
            {
                var sentinel = request.Options.LastOrDefault(option => SentinelOption.IsMatch(option))
                               ?? request.Options.LastOrDefault();
                return new PiNativeResponse(
                    BuildResponse(request.Id, value: sentinel ?? "Type something."),
                    answer?.Text ?? "",
                    false);
            }
            var raw = MatchRawOption(request.Options, chosen) ?? chosen ?? "";
            return new PiNativeResponse(BuildResponse(request.Id, value: raw), null, true);
        }

        if (LooksLikeMultiSelect(request))
        {
            var value = FormatMultiSelect(request, answer);
            return new PiNativeResponse(BuildResponse(request.Id, value: value), null, true);
        }

        return new PiNativeResponse(BuildResponse(request.Id, value: answer?.Text ?? answer?.Selected.FirstOrDefault() ?? ""), null, true);
    }

    public static bool LooksLikeMultiSelect(PiExtensionUiRequest request) =>
        request.Method is "input" or "editor" &&
        (string.Equals(request.Placeholder, "1,3", StringComparison.Ordinal) ||
         (request.Title?.Contains("comma-separated", StringComparison.OrdinalIgnoreCase) ?? false) ||
         (request.Title?.Contains("numbers of all that apply", StringComparison.OrdinalIgnoreCase) ?? false));

    private static AgentQuestionItemData BuildSelect(PiExtensionUiRequest request, string? header, string question)
    {
        var options = new List<AgentQuestionOptionData>();
        var freeform = false;
        foreach (var raw in request.Options)
        {
            if (SentinelOption.IsMatch(raw))
            {
                freeform = true;
                options.Add(new AgentQuestionOptionData { Label = "Type something.", Description = "Free-form answer" });
                continue;
            }
            var match = NumberedOption.Match(raw);
            options.Add(match.Success
                ? new AgentQuestionOptionData { Label = match.Groups["label"].Value, Description = match.Groups["desc"].Value }
                : new AgentQuestionOptionData { Label = raw });
        }
        return new AgentQuestionItemData
        {
            QuestionId = "q0",
            Question = string.IsNullOrWhiteSpace(question) ? request.Title ?? "Select" : question,
            Header = header,
            AllowFreeform = freeform,
            Options = options
        };
    }

    private static AgentQuestionItemData BuildInput(PiExtensionUiRequest request, string? header, string question)
    {
        if (!LooksLikeMultiSelect(request))
        {
            return new AgentQuestionItemData
            {
                QuestionId = "q0",
                Question = string.IsNullOrWhiteSpace(question) ? request.Title ?? "Input" : question,
                Header = header,
                AllowFreeform = true,
                Placeholder = request.Placeholder ?? request.Prefill
            };
        }

        var options = new List<AgentQuestionOptionData>();
        foreach (var line in (request.Title ?? "").Split('\n'))
        {
            var match = NumberedOption.Match(line.Trim());
            if (match.Success)
                options.Add(new AgentQuestionOptionData
                {
                    Label = match.Groups["label"].Value,
                    Description = match.Groups["desc"].Value
                });
        }
        return new AgentQuestionItemData
        {
            QuestionId = "q0",
            Question = FirstLine(question),
            Header = header,
            MultiSelect = true,
            AllowFreeform = true,
            AllowEmpty = true,
            Placeholder = request.Placeholder,
            Options = options
        };
    }

    private static string FormatMultiSelect(PiExtensionUiRequest request, AgentQuestionAnswerData? answer)
    {
        if (answer is null) return "";
        if (!string.IsNullOrWhiteSpace(answer.Text) && answer.Selected.Count == 0) return answer.Text.Trim();
        if (answer.Selected.Count == 0) return "";
        var labels = ParseMultiLabels(request.Title);
        var indexes = new List<int>();
        foreach (var label in answer.Selected)
        {
            var index = labels.FindIndex(item => string.Equals(item, label, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return answer.Text?.Trim() ?? string.Join(", ", answer.Selected);
            indexes.Add(index + 1);
        }
        return string.Join(",", indexes.Distinct());
    }

    private static List<string> ParseMultiLabels(string? title)
    {
        var labels = new List<string>();
        foreach (var line in (title ?? "").Split('\n'))
        {
            var match = NumberedOption.Match(line.Trim());
            if (match.Success) labels.Add(match.Groups["label"].Value);
        }
        return labels;
    }

    private static string? MatchRawOption(IReadOnlyList<string> options, string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var exact = options.FirstOrDefault(option => option == label);
        if (exact is not null) return exact;
        foreach (var option in options)
        {
            if (SentinelOption.IsMatch(option) && AgentQuestionCoordinator.IsFreeformSentinel(label)) return option;
            var match = NumberedOption.Match(option);
            if (match.Success && string.Equals(match.Groups["label"].Value, label, StringComparison.Ordinal))
                return option;
        }
        if (int.TryParse(label, out var index))
        {
            var prefixed = options.FirstOrDefault(option => option.StartsWith(index + ".", StringComparison.Ordinal));
            if (prefixed is not null) return prefixed;
        }
        return null;
    }

    private static (string? Header, string Question) SplitTitle(string? title)
    {
        var text = title ?? "";
        var preview = text.IndexOf("\n\n--- ", StringComparison.Ordinal);
        if (preview >= 0) text = text[..preview];
        var instructions = text.IndexOf("\n\nEnter the numbers", StringComparison.OrdinalIgnoreCase);
        if (instructions >= 0) text = text[..instructions];
        string? header = null;
        var headerMatch = HeaderPrefix.Match(text);
        if (headerMatch.Success)
        {
            header = headerMatch.Groups["header"].Value;
            text = text[headerMatch.Length..];
        }
        var line = text.Split('\n', 2)[0].Trim();
        return (header, line);
    }

    private static string FirstLine(string question)
    {
        var line = question.Split('\n', 2)[0].Trim();
        return line.Length == 0 ? "Select all that apply" : line;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static int? ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : null;
}

public sealed record PiExtensionUiRequest(
    string Id,
    string Method,
    string? Title,
    string? Message,
    string? Placeholder,
    string? Prefill,
    IReadOnlyList<string> Options,
    bool ExpectsResponse,
    int? TimeoutMs);

public sealed record PiNativeResponse(string Json, string? StashFreeform, bool ClearStash);
