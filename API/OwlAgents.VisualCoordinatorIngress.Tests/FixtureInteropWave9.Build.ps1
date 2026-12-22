param([switch]$Build, [switch]$Test, [switch]$RegressionWave8)
$ErrorActionPreference = 'Stop'
if (-not ($Build -or $Test -or $RegressionWave8)) { Write-Output 'DISABLED_BY_DEFAULT'; exit 2 }
$root = Join-Path $env:TEMP ('owlagents-interop-wave9-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
function SourceHashes {
    $hashes = [ordered]@{}
    Get-ChildItem (Join-Path $repo 'API') -Recurse -File | Where-Object {
        $_.FullName -notmatch '[\\/](bin|obj|artifacts|\.git)[\\/]' -and
        $_.Extension -in '.cs', '.csproj', '.props', '.targets', '.ps1', '.json', '.md', '.slnx'
    } | Sort-Object FullName | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($repo, $_.FullName).Replace('\', '/')
        $hashes[$relative] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    return ($hashes | ConvertTo-Json -Compress)
}
$before = SourceHashes
Set-Content (Join-Path $root 'source-before.json') $before -Encoding utf8
($before | ConvertFrom-Json -AsHashtable).Keys | ForEach-Object {
    $destination = Join-Path (Join-Path $root 'sources') $_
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
$completed = $false
$exits = [ordered]@{}
function Build-LocalProject([string]$project, [string]$label) {
    & dotnet restore $project --artifacts-path $artifacts --packages (Join-Path $root 'packages') `
        --source $cache -p:NuGetAudit=false -p:GeneratePackageOnBuild=false `
        --disable-parallel 2>&1 | Set-Content (Join-Path $root "$label-restore.log") -Encoding utf8
    $exits["$label-restore"] = $LASTEXITCODE
    if ($LASTEXITCODE -ne 0) { throw "$label restore failed" }
    & dotnet build $project --no-restore --artifacts-path $artifacts -c Release -p:NuGetAudit=false `
        -p:GeneratePackageOnBuild=false -p:UseSharedCompilation=false --disable-build-servers `
        2>&1 | Set-Content (Join-Path $root "$label-build.log") -Encoding utf8
    $exits["$label-build"] = $LASTEXITCODE
    if ($LASTEXITCODE -ne 0) { throw "$label build failed" }
}
try {
    & dotnet --info 2>&1 | Set-Content (Join-Path $root 'sdk.log') -Encoding utf8
    $schema = Join-Path $PSScriptRoot 'FixtureInteropWave9.protocol.schema.json'
    $ping = '{"schema":"owl.visual.fixture-interop/v1","op":"ping","id":"p1"}'
    $invalidPing = '{"schema":"owl.visual.fixture-interop/v1","op":"ping","id":"p1","unexpected":true}'
    $ready = '{"schema":"owl.visual.fixture-interop/v1","event":"ready","sequence":1,"id":null,"sessionId":"11111111-1111-4111-8111-111111111111","processId":1,"processCreatedUtc":"2026-01-01T00:00:00Z"}'
    $schemaChecks = [ordered]@{
        validCommand = (Test-Json -Json $ping -SchemaFile $schema -ErrorAction SilentlyContinue)
        rejectsExtra = (-not (Test-Json -Json $invalidPing -SchemaFile $schema -ErrorAction SilentlyContinue))
        validEvent = (Test-Json -Json $ready -SchemaFile $schema -ErrorAction SilentlyContinue)
        rejectsMissingSequence = (-not (Test-Json -Json $ready.Replace('"sequence":1,', '') -SchemaFile $schema -ErrorAction SilentlyContinue))
    }
    $schemaChecks | ConvertTo-Json | Set-Content (Join-Path $root 'schema-validation.json') -Encoding utf8
    if ($schemaChecks.Values -contains $false) { throw 'Protocol schema validation failed' }
    Build-LocalProject (Join-Path $PSScriptRoot 'FixtureInteropWave9.csproj') 'host'
    $dll = Join-Path $artifacts 'bin/FixtureInteropWave9/release/FixtureInteropWave9.dll'
    $descriptor = [ordered]@{ schema = 'owl.visual.fixture-interop-build/v1'; hostDll = $dll;
        hostSha256 = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant();
        executable = 'dotnet'; arguments = @($dll, '--host', '--fixture-only', '--private-stdio');
        requiresPrivateRedirectedStdio = $true; launchesBrowser = $false; production = $false;
        protocol = 'owl.visual.fixture-interop/v1'; root = $root;
        protocolSchema = (Join-Path $root 'sources/API/OwlAgents.VisualCoordinatorIngress.Tests/FixtureInteropWave9.protocol.schema.json') }
    $descriptor | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $root 'build.json') -Encoding utf8
    if ($Test) {
        # The test parent consumes child credential stdout ONLY in memory; this output is sanitized.
        & dotnet $dll --self-test (Join-Path $root 'results.json') 2>&1 | Tee-Object (Join-Path $root 'tests.log')
        $exits['tests'] = $LASTEXITCODE
        if ($LASTEXITCODE -ne 0) { throw 'Wave9 tests failed' }
    }
    if ($RegressionWave8) {
        Build-LocalProject (Join-Path $PSScriptRoot 'OwlAgents.VisualCoordinatorIngress.Tests.csproj') 'wave8'
        & dotnet (Join-Path $artifacts 'bin/OwlAgents.VisualCoordinatorIngress.Tests/release/OwlAgents.VisualCoordinatorIngress.Tests.dll') `
            --fixture-only (Join-Path $root 'wave8-results.json') 2>&1 | Tee-Object (Join-Path $root 'wave8-tests.log')
        $exits['wave8-tests'] = $LASTEXITCODE
        if ($LASTEXITCODE -ne 0) { throw 'Wave8 regression failed' }
    }
    $completed = $true
    $descriptor | ConvertTo-Json -Compress -Depth 5 | Write-Output
}
finally {
    $after = SourceHashes
    Set-Content (Join-Path $root 'source-after.json') $after -Encoding utf8
    [ordered]@{ completed = $completed; sourceDrift = ($before -cne $after); exits = $exits; root = $root } |
        ConvertTo-Json -Depth 5 | Set-Content (Join-Path $root 'execution.json') -Encoding utf8
    Write-Output "EVIDENCE=$root"
    if ($before -cne $after) { throw 'Source drift; evidence invalid, inspect manifests' }
}
