using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OwlAgents.Core.Services.Agents;

// Compare the canonical final text without retaining every streamed character in RAM.
// Hash UTF-16 code units directly so deltas split inside a surrogate pair compare correctly.
internal sealed class MessageTextFingerprint : IDisposable
{
    private static readonly byte[] EmptyHash = SHA256.HashData(ReadOnlySpan<byte>.Empty);
    private IncrementalHash? _hash;
    private byte[]? _trimmedHash;
    private int _trimmedLength;
    public int Length { get; private set; }

    public void Append(string text)
    {
        if (text.Length == 0) return;
        _hash ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var split = text.Length;
        while (split > 0 && char.IsWhiteSpace(text[split - 1])) split--;
        if (split > 0)
        {
            _hash.AppendData(MemoryMarshal.AsBytes(text.AsSpan(0, split)));
            _trimmedHash = _hash.GetCurrentHash();
            _trimmedLength = checked(Length + split);
        }
        _hash.AppendData(MemoryMarshal.AsBytes(text.AsSpan(split)));
        Length = checked(Length + text.Length);
    }

    public bool MatchesPrefix(string canonical, out int matchedLength)
    {
        if (canonical.Length >= Length && Matches(canonical.AsSpan(0, Length), _hash?.GetCurrentHash() ?? EmptyHash))
        {
            matchedLength = Length;
            return true;
        }
        if (canonical.Length == _trimmedLength && Matches(canonical.AsSpan(), _trimmedHash ?? EmptyHash))
        {
            matchedLength = _trimmedLength;
            return true;
        }
        matchedLength = 0;
        return false;
    }
    private static bool Matches(ReadOnlySpan<char> text, ReadOnlySpan<byte> expected)
        => CryptographicOperations.FixedTimeEquals(SHA256.HashData(MemoryMarshal.AsBytes(text)), expected);
    public void Dispose()
    {
        _hash?.Dispose();
        _hash = null;
        _trimmedHash = null;
        Length = _trimmedLength = 0;
    }
}
