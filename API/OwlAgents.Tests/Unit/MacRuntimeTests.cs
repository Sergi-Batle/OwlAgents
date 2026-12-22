using System.Diagnostics;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Agents.Todos;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class MacRuntimeTests
{
    [Fact]
    public void DataAndPiRootsUseTheSameWritableUserDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            Assert.Equal(Path.Combine(home, "Library", "Application Support", "OwlAgents"), AgentRuntimePaths.DataDirectory());
        if (OperatingSystem.IsWindows())
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OwlAgents"),
                AgentRuntimePaths.DataDirectory());
        Assert.Equal(AgentRuntimePaths.PiSessionRoot(), PiTodoJsonlLocator.DefaultRoot(null));
        var custom = Path.Combine(Path.GetTempPath(), "owl custom data");
        Assert.Equal(Path.Combine(custom, "pi-sessions"), AgentRuntimePaths.PiSessionRoot(dataDirectory: custom));
        Assert.Equal(custom, AgentRuntimePaths.PiSessionRoot(custom, "ignored"));
    }

    [Fact]
    public void CodexCanBeLocatedInsideEitherMacApplicationBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), "owl-mac-resolver-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var candidate in AgentCliLauncher.MacCodexPaths(root))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
                File.WriteAllText(candidate, "fixture");
                Assert.Equal(candidate, AgentCliLauncher.ResolveExe(null, ["owl-nonexistent-cli"],
                    AgentCliLauncher.MacCodexPaths(root)));
                File.Delete(candidate);
            }
            // Un override roto es un error de configuracion, no permiso para ejecutar otro binario.
            Assert.Null(AgentCliLauncher.ResolveExe(Path.Combine(root, "missing"), ["codex"],
                AgentCliLauncher.MacCodexPaths(root)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void CachedExecutableIsResolvedAgainAfterAnApplicationUpdate()
    {
        var path = Path.Combine(Path.GetTempPath(), "owl-mac-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(path, "fixture");
            string? cache = path;
            Assert.Equal(path, AgentCliLauncher.ResolveCached(ref cache, () => throw new Exception("cache should be live")));
            File.Delete(path);
            Assert.Null(AgentCliLauncher.ResolveCached(ref cache, () => null));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task UnixLauncherPreservesUtf8ArgumentsInputAndWorkingDirectoryWithSpaces()
    {
        if (OperatingSystem.IsWindows()) return;
        var cwd = Path.Combine(Path.GetTempPath(), "owl native cli " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cwd);
        try
        {
            var psi = AgentCliLauncher.CreatePsi("/bin/sh",
                ["-c", "read -r line; printf '%s\\n' \"$line\"; printf '%s' \"$1\" >&2", "probe", "á con espacios; $(sin ejecutar)"], cwd);
            Assert.Contains("/opt/homebrew/bin", psi.Environment["PATH"]);
            Assert.Contains(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
                psi.Environment["PATH"]);
            using var process = Process.Start(psi)!;
            try
            {
                await process.StandardInput.WriteLineAsync("entrada ñ UTF-8");
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, process.ExitCode);
                Assert.Equal("entrada ñ UTF-8\n", await stdout);
                Assert.Equal("á con espacios; $(sin ejecutar)", await stderr);
            }
            finally { if (!process.HasExited) process.Kill(true); }
        }
        finally { Directory.Delete(cwd, true); }
    }
}
