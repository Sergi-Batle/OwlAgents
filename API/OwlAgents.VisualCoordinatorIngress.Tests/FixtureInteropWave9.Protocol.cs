using System.Text;
using System.Text.Json;

namespace OwlAgents.VisualCoordinatorIngress.Tests.InteropWave9;

internal static class Protocol
{
    internal const string Schema = "owl.visual.fixture-interop/v1";
    internal const int ControlTimeoutMs = 5000, MaxLine = 16384;
    internal static bool Shape(JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = value.EnumerateObject().Select(p => p.Name).ToArray();
        return names.Length == keys.Length && names.Distinct(StringComparer.Ordinal).Count() == keys.Length &&
            keys.All(k => names.Contains(k, StringComparer.Ordinal));
    }
    internal static string Text(JsonElement m, string key) => m.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
        ? p.GetString()! : throw new InvalidDataException();
    internal static int Number(JsonElement m, string key, int min, int max) => m.TryGetProperty(key, out var p) &&
        p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) && n >= min && n <= max ? n : throw new InvalidDataException();
    internal static bool Boolean(JsonElement m, string key) => m.TryGetProperty(key, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? p.GetBoolean() : throw new InvalidDataException();
    internal static bool Opaque(string value, int max = 96) => value.Length >= 1 && value.Length <= max &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');
    internal static JsonDocument Parse(string line) => JsonDocument.Parse(line,
        new JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
    internal static string Id(JsonElement m)
    {
        if (m.ValueKind != JsonValueKind.Object || Text(m, "schema") != Schema || !Opaque(Text(m, "id"), 64)) throw new InvalidDataException();
        return Text(m, "id");
    }

    // Read bounded characters, not StreamReader.ReadLine's unbounded allocation. The outer
    // WaitAsync also bounds an OS pipe read that cannot be cancelled immediately on Windows.
    internal static Task<string?> ReadLine(StreamReader reader, CancellationToken ct) => Task.Run(async () =>
    {
        var text = new StringBuilder(); var one = new char[1];
        while (await reader.ReadAsync(one.AsMemory(), ct) == 1)
        {
            if (one[0] == '\n') return text.Length > 0 && text[^1] == '\r' ? text.ToString(0, text.Length - 1) : text.ToString();
            if (text.Length >= MaxLine) throw new InvalidDataException();
            text.Append(one[0]);
        }
        if (text.Length != 0) throw new InvalidDataException(); // unterminated message is not a command
        return (string?)null;
    }, ct).WaitAsync(ct);
}

internal sealed class PrivateOutput : IDisposable
{
    private readonly StreamWriter _writer = new(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _sequence;
    internal readonly Guid SessionId = Guid.NewGuid();
    internal async Task Send(string kind, string? id, object payload, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var properties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(payload))!;
            var envelope = new Dictionary<string, object?> { ["schema"] = Protocol.Schema, ["event"] = kind,
                ["sequence"] = ++_sequence, ["id"] = id, ["sessionId"] = SessionId.ToString("D") };
            foreach (var (key, value) in properties) envelope.Add(key, value);
            var line = JsonSerializer.Serialize(envelope);
            // A parent which stops draining stdout cannot prevent authority/host cleanup.
            await Task.Run(async () => await _writer.WriteLineAsync(line.AsMemory(), ct), ct).WaitAsync(ct);
        }
        finally { _gate.Release(); }
    }
    // Do not synchronously Flush/Dispose a blocked pipe during fail-closed process exit.
    public void Dispose() { _gate.Dispose(); }
}
