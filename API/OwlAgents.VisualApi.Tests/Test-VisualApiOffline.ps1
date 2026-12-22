param(
    [Parameter(Mandatory = $true)]
    [switch]$CoreContractClosed,
    [string]$ArtifactsRoot = (Join-Path $env:TEMP ('owlagents-visual-api-' + [guid]::NewGuid().ToString('N')))
)
$ErrorActionPreference = 'Stop'
if (-not $CoreContractClosed) { throw 'CORE contract closure must be confirmed before compiling.' }
$tempRoot = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$ArtifactsRoot = [IO.Path]::GetFullPath($ArtifactsRoot)
if (-not $ArtifactsRoot.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'All build/test artifacts must be isolated under TEMP.'
}
New-Item -ItemType Directory -Force -Path $ArtifactsRoot | Out-Null
$project = Join-Path $PSScriptRoot 'OwlAgents.VisualApi.Tests.csproj'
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
$artifacts = Join-Path $ArtifactsRoot 'artifacts'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

# Cached packages and the LOCAL feed only; no NuGet network, SQL, DEMO, production host or services.
& dotnet restore $project --artifacts-path $artifacts `
    -p:GeneratePackageOnBuild=false -p:NuGetAudit=false --disable-parallel 2>&1 |
    Tee-Object -FilePath (Join-Path $ArtifactsRoot 'restore.log')
if ($LASTEXITCODE -ne 0) { throw "Restore failed: $LASTEXITCODE" }
if ((ContractHashes) -cne $before) { throw 'CORE changed during restore; wait for contract closure and rerun.' }
& dotnet build $project --no-restore --artifacts-path $artifacts -c Release `
    -p:GeneratePackageOnBuild=false -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers 2>&1 |
    Tee-Object -FilePath (Join-Path $ArtifactsRoot 'build-final.log')
if ($LASTEXITCODE -ne 0) { throw "Build failed: $LASTEXITCODE" }
if ((ContractHashes) -cne $before) { throw 'CORE changed during build; results are not final.' }
$dll = Join-Path $artifacts 'bin\OwlAgents.VisualApi.Tests\release\OwlAgents.VisualApi.Tests.dll'
& dotnet $dll (Join-Path $ArtifactsRoot 'offline-results.json') 2>&1 |
    Tee-Object -FilePath (Join-Path $ArtifactsRoot 'offline-tests.log')
if ($LASTEXITCODE -ne 0) { throw "Offline tests failed: $LASTEXITCODE" }
$after = ContractHashes
Set-Content -LiteralPath (Join-Path $ArtifactsRoot 'core-contract-after.json') -Value $after -Encoding utf8
if ($after -cne $before) { throw 'CORE changed during tests; results are not final.' }
Write-Output "OFFLINE synthetic evidence only: $ArtifactsRoot"
