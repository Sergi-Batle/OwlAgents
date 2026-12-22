using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.Agents;

// Los límites y la validación de MIME viven en API/Business. Esta clase solo adapta el input ya
// validado al dialecto de cada runtime y materializa las imágenes que Codex exige como fichero local.
public static class AgentRichInput
{
    public static IReadOnlyList<AgentInputItemData> Normalize(IReadOnlyList<AgentInputItemData>? input,
        string? fallbackText)
    {
        if (input is { Count: > 0 }) return input;
        return string.IsNullOrWhiteSpace(fallbackText)
            ? []
            : [new AgentInputItemData { Type = "text", Text = fallbackText }];
    }

    public static object[] Claude(IReadOnlyList<AgentInputItemData>? input, string? fallbackText)
        => Normalize(input, fallbackText).Select(item => IsImage(item)
            ? (object)new
            {
                type = "image",
                source = new { type = "base64", media_type = item.MimeType, data = item.DataBase64 }
            }
            : new { type = "text", text = item.Text ?? "" }).ToArray();

    // Pi RPC espera texto en message e imágenes en prompt.images. El `id` es el campo de correlación
    // del protocolo: pi lo devuelve en su `response`, que es la única confirmación de que aceptó el
    // prompt. Sin id no hay forma de saber si el turno llegó al CLI.
    public static object PiPrompt(IReadOnlyList<AgentInputItemData>? input, string? fallbackText, string type,
        string? requestId = null, string? streamingBehavior = null)
    {
        var normalized = Normalize(input, fallbackText);
        var text = string.Join("\n", normalized.Where(item => !IsImage(item))
            .Select(item => item.Text).Where(value => !string.IsNullOrWhiteSpace(value))!);
        var images = normalized.Where(IsImage).Select(item => new
        {
            name = item.Name,
            mimeType = item.MimeType,
            data = item.DataBase64
        }).ToArray();
        var prompt = new Dictionary<string, object> { ["type"] = type, ["message"] = text };
        if (!string.IsNullOrWhiteSpace(requestId)) prompt["id"] = requestId;
        if (images.Length > 0) prompt["images"] = images;
        if (!string.IsNullOrWhiteSpace(streamingBehavior)) prompt["streamingBehavior"] = streamingBehavior;
        return prompt;
    }

    // ACP usa bloques content; Grok interpreta image/data MIME/base64.
    public static object[] Grok(IReadOnlyList<AgentInputItemData>? input, string? fallbackText)
        => Normalize(input, fallbackText).Select(item => IsImage(item)
            ? (object)new { type = "image", mimeType = item.MimeType, data = item.DataBase64 }
            : new { type = "text", text = item.Text ?? "" }).ToArray();

    public static MaterializedCodexInput MaterializeCodex(IReadOnlyList<AgentInputItemData>? input,
        string? fallbackText)
    {
        var files = new List<string>();
        try
        {
            var blocks = Normalize(input, fallbackText).Select(item =>
            {
                if (!IsImage(item)) return (object)new { type = "text", text = item.Text ?? "" };
                var extension = item.MimeType?.ToLowerInvariant() switch
                {
                    "image/png" => ".png",
                    "image/jpeg" => ".jpg",
                    "image/webp" => ".webp",
                    _ => ".img"
                };
                var dir = Path.Combine(Path.GetTempPath(), "owlcore-agent-input");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"{Guid.NewGuid():N}{extension}");
                File.WriteAllBytes(file, Convert.FromBase64String(item.DataBase64 ?? ""));
                files.Add(file);
                return (object)new { type = "localImage", path = file };
            }).ToArray();
            return new MaterializedCodexInput(blocks, files);
        }
        catch
        {
            foreach (var file in files) TryDelete(file);
            throw;
        }
    }

    private static bool IsImage(AgentInputItemData item)
        => string.Equals(item.Type, "image", StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch { }
    }
}

public sealed class MaterializedCodexInput(IReadOnlyList<object> blocks, IReadOnlyList<string> files) : IDisposable
{
    public IReadOnlyList<object> Blocks { get; } = blocks;
    public void Dispose()
    {
        foreach (var file in files)
            try { File.Delete(file); } catch { }
    }
}
