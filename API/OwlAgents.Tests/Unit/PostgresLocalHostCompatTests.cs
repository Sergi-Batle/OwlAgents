using OwlAgents.Api.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PostgresLocalHostCompatTests
{
    [Fact]
    public void ResolveApiKeyPath_PrefersCurrentFileAndDoesNotCopyLegacy()
    {
        using var root = new TempHome();
        var currentDir = MacLocalCompat.ApplicationSupportDirectory(root.Path, MacLocalCompat.CurrentApplicationName);
        var preferred = MacLocalCompat.PreferredApiKeyPath(currentDir);
        var legacy = MacLocalCompat.LegacyApiKeyPath(root.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(preferred)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(preferred, "current-fake-key");
        File.WriteAllText(legacy, "legacy-fake-key");
        var resolved = MacLocalCompat.ResolveApiKeyPath(currentDir, root.Path);
        Assert.Equal(preferred, resolved);
        Assert.Equal(preferred, MacLocalCompat.EnsureApiKeyFile(currentDir, root.Path, () => throw new Exception("must not create")));
        Assert.Equal("current-fake-key", File.ReadAllText(preferred));
        Assert.Equal("legacy-fake-key", File.ReadAllText(legacy));
    }

    [Fact]
    public void ResolveApiKeyPath_FallsBackToLegacyInPlaceWithoutWriting()
    {
        using var root = new TempHome();
        var currentDir = MacLocalCompat.ApplicationSupportDirectory(root.Path, MacLocalCompat.CurrentApplicationName);
        var preferred = MacLocalCompat.PreferredApiKeyPath(currentDir);
        var legacy = MacLocalCompat.LegacyApiKeyPath(root.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "legacy-only-fake-key");
        Assert.Equal(legacy, MacLocalCompat.ResolveApiKeyPath(currentDir, root.Path));
        Assert.Equal(legacy, MacLocalCompat.EnsureApiKeyFile(currentDir, root.Path, () => throw new Exception("must not create")));
        Assert.False(File.Exists(preferred));
        Assert.Equal("legacy-only-fake-key", File.ReadAllText(legacy));
    }

    [Fact]
    public void EnsureApiKeyFile_CreatesOnlyPreferredWhenNothingExists()
    {
        using var root = new TempHome();
        var currentDir = MacLocalCompat.ApplicationSupportDirectory(root.Path, MacLocalCompat.CurrentApplicationName);
        var preferred = MacLocalCompat.PreferredApiKeyPath(currentDir);
        var legacy = MacLocalCompat.LegacyApiKeyPath(root.Path);
        var created = MacLocalCompat.EnsureApiKeyFile(currentDir, root.Path, () => "generated-fake-key");
        Assert.Equal(preferred, created);
        Assert.Equal("generated-fake-key", File.ReadAllText(preferred));
        Assert.False(File.Exists(legacy));
        Assert.False(Directory.Exists(MacLocalCompat.LegacyDataDirectory(root.Path)));
    }

    [Fact]
    public void NamesMatchCurrentServiceNotDiscardedPrototype()
    {
        Assert.Equal("OwlAgents", MacLocalCompat.CurrentApplicationName);
        Assert.Equal("OwlAgentsMacos", MacLocalCompat.LegacyApplicationName);
        Assert.Equal("api-key.txt", MacLocalCompat.ApiKeyFileName);
    }

    private sealed class TempHome : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "owl-mac-compat-" + Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }
}
