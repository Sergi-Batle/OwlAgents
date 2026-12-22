param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('owlagents-visual-ws-wave4-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$api = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$repo = [IO.Path]::GetFullPath((Join-Path $api '..'))
$project = Join-Path $PSScriptRoot 'OwlAgents.VisualSocket.Tests.csproj'
$paths = @(
    'API/OwlAgents.Api/Agents/VisualIngestSocket.cs',
    'API/OwlAgents.Api/Agents/VisualFrameSocket.cs',
    'API/OwlAgents.Api/Endpoints/VisualSocketEndpoints.cs',
    'API/OwlAgents.Api/Endpoints/VisualSessionEndpoints.cs',
    'API/OwlAgents.Api/Agents/VisualSessionEventsStream.cs',
    'API/OwlAgents.Api/Agents/HttpAgentCallerContext.cs',
    'API/OwlAgents.Api/Agents/AgentApiAuthorization.cs',
    'API/OwlAgents.Api/Agents/AgentApiKeyHandler.cs',
    'API/OwlAgents.Api/Endpoints/AgentSessionEndpoints.cs',
    'API/OwlAgents.Core/Services/Agents/IAgentCallerContext.cs',
    'API/OwlAgents.Api/Program.cs', 'API/Directory.Build.props'
)
$paths += Get-ChildItem (Join-Path $api 'OwlAgents.Core/Services/Visual') -Filter '*.cs' -File | ForEach-Object { 'API/OwlAgents.Core/Services/Visual/' + $_.Name }
$paths += Get-ChildItem $PSScriptRoot -File | ForEach-Object { 'API/OwlAgents.VisualSocket.Tests/' + $_.Name }
function SourceHashes {
    $hashes = [ordered]@{}
    foreach ($path in ($paths | Sort-Object -Unique)) {
        $hashes[$path] = (Get-FileHash -LiteralPath (Join-Path $repo $path) -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    return ($hashes | ConvertTo-Json -Compress)
}
$before = SourceHashes
Set-Content (Join-Path $root 'source-before.json') $before -Encoding utf8
foreach ($path in $paths) {
    $destination = Join-Path (Join-Path $root 'sources') $path
    New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo $path) -Destination $destination
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$artifacts = Join-Path $root 'artifacts'
& dotnet restore $project --artifacts-path $artifacts `
    -p:GeneratePackageOnBuild=false -p:NuGetAudit=false --disable-parallel 2>&1 | Tee-Object (Join-Path $root 'restore.log')
if ($LASTEXITCODE -ne 0) { throw "Restore failed; evidence: $root" }
& dotnet build $project --no-restore --artifacts-path $artifacts -c Release `
    -p:GeneratePackageOnBuild=false -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers 2>&1 | Tee-Object (Join-Path $root 'build.log')
if ($LASTEXITCODE -ne 0) { throw "Build failed; evidence: $root" }
if ((SourceHashes) -cne $before) { throw "Source drift during build; evidence invalid: $root" }
& dotnet (Join-Path $artifacts 'bin/OwlAgents.VisualSocket.Tests/release/OwlAgents.VisualSocket.Tests.dll') `
    (Join-Path $root 'results.json') 2>&1 | Tee-Object (Join-Path $root 'tests.log')
$testExit = $LASTEXITCODE
$after = SourceHashes
Set-Content (Join-Path $root 'source-after.json') $after -Encoding utf8
if ($after -cne $before) { throw "Source drift during tests; evidence invalid: $root" }
Write-Output "EVIDENCE=$root"
if ($testExit -ne 0) { throw "Synthetic tests failed ($testExit); evidence: $root" }
