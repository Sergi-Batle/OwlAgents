using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class MessageTextFingerprintTests
{
    [Theory]
    [InlineData("hello \n", "world  ", "hello \nworld", true, 12)]
    [InlineData("hello", " world", "hello world suffix", true, 11)]
    [InlineData("hello", " world", "different", false, 0)]
    [InlineData("  ", "\t\n", "", true, 0)]
    [InlineData("", "", "new final text", true, 0)]
    [InlineData("hello\n", "", "hello suffix", false, 0)]
    public void PrefixAndTrimmedCanonicalKeepTheStreamingSemantics(string first, string second,
        string canonical, bool matches, int length)
    {
        using var fingerprint = new MessageTextFingerprint();
        fingerprint.Append(first);
        fingerprint.Append(second);
        Assert.Equal(matches, fingerprint.MatchesPrefix(canonical, out var matched));
        Assert.Equal(length, matched);
    }

    [Fact]
    public void DeltasSplitInsideASurrogatePairMatchTheCanonicalText()
    {
        using var fingerprint = new MessageTextFingerprint();
        fingerprint.Append("a\ud83d");
        fingerprint.Append("\ude00\n");
        Assert.True(fingerprint.MatchesPrefix("a😀", out var matched));
        Assert.Equal(3, matched);
    }
}
