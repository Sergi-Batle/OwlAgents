param([switch]$Offline, [switch]$Regression, [switch]$BuildOnly)
$ErrorActionPreference = 'Stop'
if (-not ($Offline -or $BuildOnly)) { Write-Output 'DISABLED_BY_DEFAULT'; exit 2 }
$root = Join-Path $env:TEMP ('owlagents-auth-readonly-wave13-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
function SourceHashes {
    $hashes = [ordered]@{}
    Get-ChildItem (Join-Path $repo 'API') -Recurse -File | Where-Object {
        $_.FullName -notmatch '[\\/](bin|obj|artifacts|\.git)[\\/]' -and
        $_.Extension -in '.cs', '.csproj', '.props', '.targets', '.ps1', '.json', '.md', '.slnx'
    } | Sort-Object FullName | ForEach-Object {
        $path = [IO.Path]::GetRelativePath($repo, $_.FullName).Replace('\', '/')
        $hashes[$path] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    return ($hashes | ConvertTo-Json -Compress)
}
$before = SourceHashes
Set-Content (Join-Path $root 'source-before.json') $before -Encoding utf8
($before | ConvertFrom-Json -AsHashtable).Keys | ForEach-Object {
    $destination = Join-Path (Join-Path $root 'sources') ('OwlAgents/' + $_)
    New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo $_) -Destination $destination
}
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$env:DOTNET_CLI_HOME = Join-Path $root 'cli-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_NOLOGO = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
$artifacts = Join-Path $root 'artifacts'
$completed = $false; $exits = [ordered]@{}
function Build-LocalProject([string]$project, [string]$label) {
    & dotnet restore $project --artifacts-path $artifacts --packages (Join-Path $root 'packages') `
        --source $cache -p:GeneratePackageOnBuild=false -p:NuGetAudit=false `
        --disable-parallel 2>&1 | Set-Content (Join-Path $root "$label-restore.log") -Encoding utf8
    $exits["$label-restore"] = $LASTEXITCODE
    if ($LASTEXITCODE -ne 0) { throw "$label restore failed" }
    & dotnet build $project --no-restore --artifacts-path $artifacts -c Release -p:GeneratePackageOnBuild=false `
        -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers 2>&1 | Set-Content (Join-Path $root "$label-build.log") -Encoding utf8
    $exits["$label-build"] = $LASTEXITCODE
    if ($LASTEXITCODE -ne 0) { throw "$label build failed" }
}
try {
    & dotnet --info 2>&1 | Set-Content (Join-Path $root 'sdk.log') -Encoding utf8
    Build-LocalProject (Join-Path $PSScriptRoot 'OwlAgents.VisualReadOnlyAuth.Tests.csproj') 'auth'
    if (-not $BuildOnly) {
        & dotnet (Join-Path $artifacts 'bin/OwlAgents.VisualReadOnlyAuth.Tests/release/OwlAgents.VisualReadOnlyAuth.Tests.dll') `
            --offline-auth (Join-Path $root 'results.json') 2>&1 | Tee-Object (Join-Path $root 'tests.log')
        $exits['auth-tests'] = $LASTEXITCODE
        if ($LASTEXITCODE -ne 0) { throw 'Read-only auth tests failed' }
    }
    # The ORIGINAL handler was modified, so the suites that depend on it are the regression gate.
    if ($Regression -and -not $BuildOnly) {
        Build-LocalProject (Join-Path $repo 'API/OwlAgents.VisualMetadata.Tests/OwlAgents.VisualMetadata.Tests.csproj') 'metadata'
        & dotnet (Join-Path $artifacts 'bin/OwlAgents.VisualMetadata.Tests/release/OwlAgents.VisualMetadata.Tests.dll') `
            --offline-metadata (Join-Path $root 'metadata-results.json') 2>&1 | Tee-Object (Join-Path $root 'metadata-tests.log')
        $exits['metadata-tests'] = $LASTEXITCODE
        if ($LASTEXITCODE -ne 0) { throw 'Metadata wave12 regression failed' }
        Build-LocalProject (Join-Path $repo 'API/OwlAgents.VisualApi.Tests/OwlAgents.VisualApi.Tests.csproj') 'legacy-api'
        & dotnet (Join-Path $artifacts 'bin/OwlAgents.VisualApi.Tests/release/OwlAgents.VisualApi.Tests.dll') `
            (Join-Path $root 'legacy-api-results.json') 2>&1 | Tee-Object (Join-Path $root 'legacy-api-tests.log')
        $exits['legacy-api-tests'] = $LASTEXITCODE
        if ($LASTEXITCODE -ne 0) { throw 'Visual API regression failed' }
    }
    $completed = $true
}
finally {
    $after = SourceHashes
    Set-Content (Join-Path $root 'source-after.json') $after -Encoding utf8
    [ordered]@{ completed = $completed; sourceDrift = ($before -cne $after); exits = $exits; root = $root;
        regression = [bool]$Regression; buildOnly = [bool]$BuildOnly } |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $root 'execution.json') -Encoding utf8
    Write-Output "EVIDENCE=$root"
    if ($before -cne $after) { throw 'Source drift; no final PASS, inspect manifests' }
}
