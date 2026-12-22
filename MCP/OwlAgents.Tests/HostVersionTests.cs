using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using OwlAgents.Mcp.Infrastructure;

namespace OwlAgents.Tests;

public sealed class HostVersionTests
{
    private static string RepoFile(string relative)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(relative);
    }

    [Fact]
    public void BinaryCarriesInformationalVersionAndCommitWithoutLiveGit()
    {
        var assembly = typeof(OwlAgents.Mcp.Program).Assembly;
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
        Assert.Matches("^(?:[0-9a-f]{12,64}|unknown)$", HostVersion.Commit);
        if (HostVersion.Commit == "unknown") Assert.Equal("unknown", metadata["Dirty"]);
        Assert.Equal(metadata["Commit"], HostVersion.Commit);
        Assert.Equal(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion, HostVersion.Version);
        Assert.Contains("+" + HostVersion.Commit, HostVersion.Version);
        Assert.Equal(metadata["Dirty"] == "true", HostVersion.Version.EndsWith(".dirty", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("false", "1.0.0+0123456789ab")]
    [InlineData("true", "1.0.0+0123456789ab.dirty")]
    public async Task BuildTargetHonorsPublicationIdentityProperties(string dirty, string expected)
    {
        var project = RepoFile("MCP/OwlAgents.Mcp/OwlAgents.Mcp.csproj");
        var output = await Run("dotnet", ["msbuild", project, "-nologo", "-t:GetAssemblyVersion", "-getProperty:InformationalVersion",
            "-p:Version=1.0.0", "-p:SourceRevisionId=0123456789ab", "-p:OwlAgentsBuildDirty=" + dirty]);
        Assert.Equal(expected, output.Trim());
    }

    [Fact]
    public async Task PublicationScriptParsesAndManifestIsTestedWithoutExecutingPublication()
    {
        var script = RepoFile("MCP/scripts/Publish-OwlAgentsMcp.ps1");
        // Parse the script, then execute ONLY the pure manifest function extracted from its AST.
        // Never invoke/dot-source the publication script, its Git function or any publish command.
        var command = $$"""
            $ErrorActionPreference = 'Stop'
            $tokens = $null; $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{script.Replace("'", "''")}}', [ref]$tokens, [ref]$errors)
            if ($errors.Count) { throw ($errors | Out-String) }
            $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-OwlAgentsPublicationManifest' }, $true)
            if ($null -eq $function) { throw 'Manifest function missing' }
            . ([scriptblock]::Create($function.Extent.Text))
            $publish = @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'dotnet' -and $node.CommandElements[1].Extent.Text -eq 'publish' }, $true))
            if ($publish.Count -ne 2) { throw 'Expected two publish commands' }
            $server = $publish | Where-Object { $_.Extent.Text -match '\$serverProject' }
            if ($server.Extent.Text -notmatch '\$revisionProperty' -or $server.Extent.Text -notmatch '\$dirtyProperty') { throw 'Missing binary identity properties' }
            Get-OwlAgentsPublicationManifest ([pscustomobject]@{commit='0123456789ab';dirty=$true}) '1.0.0+0123456789ab.dirty' | ConvertTo-Json -Compress
            """;
        var shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
        var output = await Run(shell, ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command))]);
        using var json = JsonDocument.Parse(output);
        var manifest = json.RootElement;
        Assert.Equal(new[] { "commit", "dirty", "publishedAt", "version" }, manifest.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("0123456789ab", manifest.GetProperty("commit").GetString());
        Assert.True(manifest.GetProperty("dirty").GetBoolean());
        Assert.Equal("1.0.0+0123456789ab.dirty", manifest.GetProperty("version").GetString());
        Assert.Equal(TimeSpan.Zero, manifest.GetProperty("publishedAt").GetDateTimeOffset().Offset);
        var text = File.ReadAllText(script);
        Assert.Contains("Join-Path $serverOutput 'version.json'", text);
        Assert.True(text.IndexOf("Get-OwlAgentsPublicationManifest $identity $version", StringComparison.Ordinal) <
            text.IndexOf("New-Item -ItemType Junction", StringComparison.Ordinal));
    }

    private static async Task<string> Run(string command, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(command) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }
}
