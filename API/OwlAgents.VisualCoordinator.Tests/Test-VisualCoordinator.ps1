param()
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('owlagents-visual-coordinator-wave6-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$project = Join-Path $PSScriptRoot 'OwlAgents.VisualCoordinator.Tests.csproj'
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
$cacheSource = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_HOME = Join-Path $root 'cli-home'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_NOLOGO = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
$artifacts = Join-Path $root 'artifacts'
$testExit = $null
try {
    & dotnet --info 2>&1 | Set-Content (Join-Path $root 'sdk.log') -Encoding utf8
    & dotnet restore $project --artifacts-path $artifacts --packages (Join-Path $root 'packages') `
        --source $cacheSource -p:GeneratePackageOnBuild=false `
        -p:NuGetAudit=false --disable-parallel 2>&1 | Tee-Object (Join-Path $root 'restore.log')
    if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
    & dotnet build $project --no-restore --artifacts-path $artifacts -c Release -p:GeneratePackageOnBuild=false `
        -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers 2>&1 | Tee-Object (Join-Path $root 'build.log')
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    if ((SourceHashes) -cne $before) { throw 'Source drift during build' }
    & dotnet (Join-Path $artifacts 'bin/OwlAgents.VisualCoordinator.Tests/release/OwlAgents.VisualCoordinator.Tests.dll') `
        --fixture-only (Join-Path $root 'results.json') 2>&1 | Tee-Object (Join-Path $root 'tests.log')
    $testExit = $LASTEXITCODE
    if ($testExit -ne 0) { throw "Tests failed ($testExit)" }
}
finally {
    $after = SourceHashes
    Set-Content (Join-Path $root 'source-after.json') $after -Encoding utf8
    [ordered]@{ testExit = $testExit; sourceDrift = ($before -cne $after); root = $root } |
        ConvertTo-Json | Set-Content (Join-Path $root 'execution.json') -Encoding utf8
    Write-Output "EVIDENCE=$root"
    if ($before -cne $after) { throw 'Source drift; inspect manifests, no final PASS' }
}
