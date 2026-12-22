using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class SessionFileChangeNormalizerTests
{
    [Fact]
    public void Normalize_UsesSlashLfAndKnownKind()
    {
        var value = SessionFileChangeNormalizer.Normalize(@"src\\File.cs", "created", "a\r\nb");
        Assert.Equal("src/File.cs", value.Path);
        Assert.Equal("add", value.Kind);
        Assert.Equal("a\nb", value.Diff);
    }

    [Fact]
    public void CreateUnifiedDiff_UsesAddAndDeletePrefixes()
    {
        var diff = SessionFileChangeNormalizer.CreateUnifiedDiff("a.txt", "before", "after", "update");
        Assert.Contains("--- a/a.txt", diff);
        Assert.Contains("+++ b/a.txt", diff);
        Assert.Contains("-before", diff);
        Assert.Contains("+after", diff);
    }

    [Fact]
    public void CreateUnifiedDiff_UsesThreeContextLinesAndSeparateHunks()
    {
        var before = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"line {i}"));
        var afterLines = Enumerable.Range(1, 20).Select(i => $"line {i}").ToArray();
        afterLines[1] = "changed 2";
        afterLines[17] = "changed 18";

        var diff = SessionFileChangeNormalizer.CreateUnifiedDiff("a.txt", before, string.Join('\n', afterLines));

        Assert.Equal(2, diff.Split('\n').Count(line => line.StartsWith("@@", StringComparison.Ordinal)));
        Assert.DoesNotContain(" line 10", diff);
        Assert.Contains(" line 5", diff);
        Assert.Contains(" line 15", diff);
    }

    [Theory]
    [InlineData(null, "one", "add", "@@ -0,0 +1,1 @@")]
    [InlineData("one", null, "delete", "@@ -1,1 +0,0 @@")]
    public void CreateUnifiedDiff_HandlesEmptySideWithoutPhantomLine(string? before, string? after, string kind, string header)
    {
        var diff = SessionFileChangeNormalizer.CreateUnifiedDiff("a.txt", before, after, kind);
        Assert.Contains(header, diff);
    }

    [Fact]
    public void Normalize_TruncatesLongDiff()
    {
        var value = SessionFileChangeNormalizer.Normalize("x", "update", new string('x', 20_001));
        Assert.EndsWith("… (truncado)", value.Diff);
    }

    [Fact]
    public void NormalizePath_MakesOnlyFilesInsideCwdRelative()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "owl-session-root");
        var inside = SessionFileChangeNormalizer.NormalizePath(Path.Combine(cwd, "src", "a.cs"), cwd);
        var outside = SessionFileChangeNormalizer.NormalizePath(Path.Combine(cwd, "..", "outside.cs"), cwd);

        Assert.Equal("src/a.cs", inside);
        Assert.True(Path.IsPathFullyQualified(outside.Replace('/', Path.DirectorySeparatorChar)));
    }
}
