using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OwlAgents.Contracts.Codex;

namespace OwlAgents.Core.Services.Codex;

/// <summary>
/// Calcula deltas sin conservar snapshots de clientes en el servidor. El cursor codifica el
/// numero de mensajes ya vistos y una huella del prefijo; asi un texto que se completa o se
/// corrige obliga a reemplazar, mientras los mensajes nuevos se anexan.
/// </summary>
public static class CodexSessionChangeCalculator
{
    // v3: la huella incluye Detail (resultados de tool items), no solo Text.
    private const string CursorVersion = "v3";

    public static GetCodexSessionChangesRs Create(CodexSessionDetailData detail, string? cursor)
    {
        ArgumentNullException.ThrowIfNull(detail);

        var messages = detail.Messages ?? [];
        var result = new GetCodexSessionChangesRs
        {
            Session = Metadata(detail),
            Cursor = CreateCursor(messages)
        };

        if (!TryParseCursor(cursor, out var previous) || previous.Count > messages.Count)
        {
            result.Reset = true;
            result.Messages = messages.ToList();
            return result;
        }

        if (previous.Count == 0)
        {
            result.Messages = messages.ToList();
            return result;
        }

        var previousLastIndex = previous.Count - 1;
        if (!Fingerprint(messages, previousLastIndex).Equals(previous.PrefixFingerprint, StringComparison.Ordinal) ||
            !IdentityFingerprint(messages[previousLastIndex]).Equals(previous.LastIdentityFingerprint, StringComparison.Ordinal))
        {
            result.Reset = true;
            result.Messages = messages.ToList();
            return result;
        }

        if (!MessageFingerprint(messages[previousLastIndex]).Equals(previous.LastMessageFingerprint, StringComparison.Ordinal))
        {
            result.ReplaceFromMessageId = messages[previousLastIndex].Id;
            result.Messages = messages.Skip(previousLastIndex).ToList();
            return result;
        }

        if (previous.Count < messages.Count)
            result.Messages = messages.Skip(previous.Count).ToList();
        return result;
    }

    private static CodexSessionDetailData Metadata(CodexSessionDetailData detail) => new()
    {
        ThreadId = detail.ThreadId,
        Name = detail.Name,
        Preview = detail.Preview,
        Cwd = detail.Cwd,
        Status = detail.Status
    };

    private static string CreateCursor(IReadOnlyList<CodexChatMessageData> messages)
    {
        if (messages.Count == 0)
            return $"{CursorVersion}.0.{Fingerprint(messages, 0)}.{Fingerprint(messages, 0)}.{Fingerprint(messages, 0)}";

        var last = messages[^1];
        return $"{CursorVersion}.{messages.Count}.{Fingerprint(messages, messages.Count - 1)}." +
               $"{IdentityFingerprint(last)}.{MessageFingerprint(last)}";
    }

    private static bool TryParseCursor(string? cursor, out CursorState state)
    {
        state = default;
        var parts = cursor?.Split('.', StringSplitOptions.None);
        if (parts is not [CursorVersion, var countPart, var prefix, var identity, var message] ||
            !int.TryParse(countPart, out var count) || count < 0 ||
            !IsFingerprint(prefix) || !IsFingerprint(identity) || !IsFingerprint(message))
            return false;

        state = new CursorState(count, prefix, identity, message);
        return true;
    }

    private static bool IsFingerprint(string value)
        => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string IdentityFingerprint(CodexChatMessageData message)
        => FingerprintValues(message.Id, message.Role);

    private static string MessageFingerprint(CodexChatMessageData message)
        => FingerprintValues(message.Id, message.Role, message.Text, message.Detail);

    private static string FingerprintValues(params string?[] values)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var value in values) AppendString(hash, value);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string Fingerprint(IReadOnlyList<CodexChatMessageData> messages, int count)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var index = 0; index < count; index++)
        {
            var message = messages[index];
            AppendString(hash, message.Id);
            AppendString(hash, message.Role);
            AppendString(hash, message.Text);
            AppendString(hash, message.Detail);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void AppendString(IncrementalHash hash, string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private readonly record struct CursorState(
        int Count,
        string PrefixFingerprint,
        string LastIdentityFingerprint,
        string LastMessageFingerprint);
}
