using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PiCommandFilePathsTests
{
    [Theory]
    [InlineData("bash")]
    [InlineData("BASH")]
    [InlineData("shell")]
    [InlineData("cmd")]
    [InlineData("powershell")]
    [InlineData("pwsh")]
    public void IsCommandTool_AcceptsShells(string name)
        => Assert.True(PiCommandFilePaths.IsCommandTool(name));

    [Theory]
    [InlineData("edit")]
    [InlineData("write")]
    [InlineData("read")]
    [InlineData(null)]
    public void IsCommandTool_RejectsOtherTools(string? name)
        => Assert.False(PiCommandFilePaths.IsCommandTool(name));

    [Fact]
    public void Extract_ResolvesRepoAssignmentAndRelativeFile()
    {
        var args = """{"command":"repo='C:/work/worktrees/TASK-845/Websites/CommonWebSite'; file='Common.WebSite.Components/Business/Organization/TaskList.razor.cs'; python - <<'PY'\nprint(1)\nPY"}""";

        var paths = PiCommandFilePaths.Extract(OperatingSystem.IsWindows() ? args : args.Replace("C:/", "/"), OperatingSystem.IsWindows() ? @"C:\work\Owl" : "/work/Owl");

        Assert.Contains(paths, path => path.Replace('\\', '/')
            .EndsWith("Websites/CommonWebSite/Common.WebSite.Components/Business/Organization/TaskList.razor.cs",
                StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, path => path.Replace('\\', '/')
            .Contains("/Owl/Common.WebSite.Components/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Extract_ExpandsDollarRepoInQuotedPath()
    {
        var args = """{"command":"repo='C:/work/worktrees/TASK-845/Websites/CommonWebSite'; razor=\"$repo/Common.WebSite.Components/UI/Form/TextArea.razor\"; printf x > \"$razor\""}""";

        var paths = PiCommandFilePaths.Extract(OperatingSystem.IsWindows() ? args : args.Replace("C:/", "/"), OperatingSystem.IsWindows() ? @"C:\work\Owl" : "/work/Owl");

        Assert.Contains(paths, path => path.Replace('\\', '/')
            .EndsWith("Websites/CommonWebSite/Common.WebSite.Components/UI/Form/TextArea.razor",
                StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Extract_UsesCwdWhenThereIsNoRepoRoot()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "owl-pi-cmd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cwd);
        try
        {
            var args = """{"command":"cat > 'src/a.cs' <<'EOF'\nclass A {}\nEOF"}""";
            var paths = PiCommandFilePaths.Extract(args, cwd);

            Assert.Contains(Path.Combine(cwd, "src", "a.cs"), paths);
        }
        finally
        {
            Directory.Delete(cwd, recursive: true);
        }
    }

    [Fact]
    public void Extract_IgnoresBareCommandsWithoutPaths()
    {
        var paths = PiCommandFilePaths.Extract("""{"command":"ls"}""", @"C:\work\Owl");
        Assert.Empty(paths);
    }

    [Fact]
    public void Extract_CapsTheNumberOfPaths()
    {
        var files = string.Join("; ", Enumerable.Range(1, 30).Select(i => $"f='C:/tmp/file-{i}.cs'"));
        var paths = PiCommandFilePaths.Extract($$"""{"command":"{{(OperatingSystem.IsWindows() ? files : files.Replace("C:/", "/"))}}"}""", cwd: null);
        Assert.Equal(PiCommandFilePaths.MaxPaths, paths.Count);
    }
}
