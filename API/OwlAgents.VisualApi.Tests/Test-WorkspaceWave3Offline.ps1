param(
    [Parameter(Mandatory = $true)]
    [switch]$CoreContractClosed,
    [string]$ArtifactsRoot = (Join-Path $env:TEMP ('owlagents-workspace-wave3-' + [guid]::NewGuid().ToString('N')))
)
$ErrorActionPreference = 'Stop'
if (-not $CoreContractClosed) { throw 'Confirm the CORE contract is closed before compiling.' }
$tempRoot = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$ArtifactsRoot = [IO.Path]::GetFullPath($ArtifactsRoot)
if (-not $ArtifactsRoot.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Build/test outputs must remain under TEMP.'
}
New-Item -ItemType Directory -Force -Path $ArtifactsRoot | Out-Null
$core = Join-Path $PSScriptRoot '..\OwlAgents.Core\Services\Visual'
function ContractHashes {
    $hashes = [ordered]@{}
    Get-ChildItem -LiteralPath $core -File -Filter '*.cs' | Sort-Object Name | ForEach-Object {
        $hashes[$_.Name] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    }
    return ($hashes | ConvertTo-Json -Compress)
}
$before = ContractHashes
Set-Content -LiteralPath (Join-Path $ArtifactsRoot 'core-contract-before.json') -Value $before -Encoding utf8
$project = [Security.SecurityElement]::Escape((Join-Path $PSScriptRoot 'OwlAgents.VisualApi.Tests.csproj'))
# Focused runner lives only in TEMP. It references, but never executes, the existing test
# executable/production Program. No edits or filtering changes to the legacy runner/tests.
Set-Content -LiteralPath (Join-Path $ArtifactsRoot 'WorkspaceWave3Runner.csproj') -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup><ProjectReference Include="$project" /></ItemGroup>
</Project>
"@ -Encoding utf8
Set-Content -LiteralPath (Join-Path $ArtifactsRoot 'Runner.cs') -Value @'
using System.Reflection;
using System.Text.Json;
using OwlAgents.VisualApi.Tests;
using Xunit;
var results = new List<object>();
var failed = 0;
var type = typeof(VisualWorkspaceWave3Tests);
foreach (var method in type.GetMethods().Where(m => m.GetCustomAttribute<FactAttribute>() is not null).OrderBy(m => m.Name))
{
    var rows = method.GetCustomAttributes<InlineDataAttribute>()
        .SelectMany(data => data.GetData(method) ?? [new object[] { null! }])
        .Select(row => row ?? [null!]).ToArray();
    if (rows.Length == 0) rows = [Array.Empty<object>()];
    foreach (var row in rows)
    {
        var name = method.Name + "(" + string.Join(",", row.Select(v => v?.ToString() ?? "null")) + ")";
        try
        {
            var result = method.Invoke(Activator.CreateInstance(type), row);
            if (result is Task task) await task;
            else if (result is ValueTask valueTask) await valueTask;
            results.Add(new { name, status = "PASS_OFFLINE" });
            Console.WriteLine("PASS_OFFLINE " + name);
        }
        catch (Exception ex)
        {
            failed++;
            var error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            results.Add(new { name, status = "FAIL", error = error.ToString() });
            Console.WriteLine("FAIL " + name + "\n" + error);
        }
    }
}
var summary = new { scope = "WORKSPACE_WAVE3_OFFLINE_TESTSERVER_NO_LISTENERS", passed = results.Count - failed, failed, results };
await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(new { summary.scope, summary.passed, summary.failed }));
return failed == 0 ? 0 : 1;
'@ -Encoding utf8
$runner = Join-Path $ArtifactsRoot 'WorkspaceWave3Runner.csproj'
$artifacts = Join-Path $ArtifactsRoot 'artifacts'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
& dotnet restore $runner --artifacts-path $artifacts `
    -p:GeneratePackageOnBuild=false -p:NuGetAudit=false --disable-parallel 2>&1 |
    Tee-Object -FilePath (Join-Path $ArtifactsRoot 'restore.log')
if ($LASTEXITCODE -ne 0) { throw "Restore failed: $LASTEXITCODE" }
if ((ContractHashes) -cne $before) { throw 'CORE changed during restore.' }
& dotnet build $runner --no-restore --artifacts-path $artifacts -c Release `
    -p:GeneratePackageOnBuild=false -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers 2>&1 |
    Tee-Object -FilePath (Join-Path $ArtifactsRoot 'build.log')
if ($LASTEXITCODE -ne 0) { throw "Build failed: $LASTEXITCODE" }
if ((ContractHashes) -cne $before) { throw 'CORE changed during build.' }
& dotnet (Join-Path $artifacts 'bin\WorkspaceWave3Runner\release\WorkspaceWave3Runner.dll') `
    (Join-Path $ArtifactsRoot 'workspace-results.json') 2>&1 |
    Tee-Object -FilePath (Join-Path $ArtifactsRoot 'workspace-tests.log')
$testExit = $LASTEXITCODE
$after = ContractHashes
Set-Content -LiteralPath (Join-Path $ArtifactsRoot 'core-contract-after.json') -Value $after -Encoding utf8
if ($after -cne $before) { throw 'CORE changed during tests; evidence is invalid.' }
if ($testExit -ne 0) { throw "Workspace tests failed: $testExit" }
Write-Output "OFFLINE workspace evidence only (not the legacy suite): $ArtifactsRoot"
