param([string]$Root = '', [string]$Baseline = '')
$ErrorActionPreference = 'Stop'
if (-not $Root) { Write-Output 'DISABLED_BY_DEFAULT'; exit 2 }
$temp = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$Root = [IO.Path]::GetFullPath($Root)
if (-not $Root.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -or
    (Split-Path $Root -Leaf) -notmatch '^owlagents-metadata-wave12-[0-9a-f]{32}$') { throw 'Own TEMP metadata evidence required' }
$r = Get-Content (Join-Path $Root 'results.json') -Raw | ConvertFrom-Json
$e = Get-Content (Join-Path $Root 'execution.json') -Raw | ConvertFrom-Json
if ($r.scope -cne 'METADATA_WAVE12_TESTSERVER_NO_LISTENERS' -or $r.failed -ne 0 -or $r.skipped -ne 0 -or
    -not $e.completed -or $e.sourceDrift) { throw 'Incomplete/failed metadata evidence' }
$p = Get-Process -Id $r.processId -ErrorAction SilentlyContinue
$created = ([datetime]$r.creationDateUtc).ToUniversalTime()
$alive = $null -ne $p -and $p.StartTime.ToUniversalTime().Ticks -eq $created.Ticks
if ($alive) { throw 'Original metadata runner still alive; no process termination authorized' }
$before = Get-Content (Join-Path $Root 'source-before.json') -Raw | ConvertFrom-Json -AsHashtable
$after = Get-Content (Join-Path $Root 'source-after.json') -Raw | ConvertFrom-Json -AsHashtable
if (($before | ConvertTo-Json -Compress -Depth 5) -cne ($after | ConvertTo-Json -Compress -Depth 5)) {
    # Hashtable order can vary. Compare entries rather than accepting a shape-only match.
    if ($before.Count -ne $after.Count -or @($before.Keys | Where-Object { $before[$_] -cne $after[$_] }).Count -ne 0) { throw 'Manifest drift' }
}
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$compiled = @($before.Keys | Where-Object { [IO.Path]::GetExtension($_) -in '.cs', '.csproj', '.ps1' })
$changedAfterTest = @($compiled | Where-Object {
    (Get-FileHash -LiteralPath (Join-Path $repo $_) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $before[$_]
})
if ($changedAfterTest.Count -ne 0) { throw 'Compiled/runner sources differ from tested cut; no final PASS' }
$sourceVerification = $null
if ($Baseline) {
    $Baseline = [IO.Path]::GetFullPath($Baseline)
    if (-not $Baseline.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) { throw 'Own TEMP baseline required' }
    $original = Get-Content -LiteralPath $Baseline -Raw | ConvertFrom-Json -AsHashtable
    $changed = @($original.Keys | Sort-Object | Where-Object {
        (Get-FileHash -LiteralPath (Join-Path $repo $_) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $original[$_]
    })
    $allowed = @('API/AGENTS_API.md', 'API/OwlAgents.Api/Agents/VisualSessionEventsStream.cs',
        'API/OwlAgents.Api/Endpoints/VisualSessionEndpoints.cs', 'API/OwlAgents.VisualApi.Tests/VisualEndpointTests.cs')
    if (@($changed | Where-Object { $_ -cnotin $allowed }).Count -ne 0) { throw 'Unexpected protected source change' }
    $sourceVerification = [ordered]@{ originalFiles = $original.Count; unchanged = $original.Count - $changed.Count; changed = $changed }
}
$hashes = [ordered]@{}
foreach ($file in @('results.json', 'execution.json', 'legacy-api-results.json', 'source-before.json', 'source-after.json')) {
    $path = Join-Path $Root $file
    if (Test-Path $path) { $hashes[$file] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }
}
[ordered]@{ schema = 'owl.visual.metadata-postflight/v1'; verifiedUtc = [datetime]::UtcNow;
    result = 'PASS_OFFLINE_METADATA_ONLY'; p0 = 'NO_GO'; os = 'NO_GO'; mutations = 'NO_GO_FOR_MUTATIONS';
    passed = $r.passed; failed = $r.failed; sourceVerification = $sourceVerification;
    processId = $r.processId; creationDateUtc = $created; sameInstanceAlive = $alive;
    artifacts = $hashes; root = $Root } | ConvertTo-Json -Depth 8 |
    Set-Content (Join-Path $Root 'verification.json') -Encoding utf8
Write-Output "PASS_OFFLINE_POSTFLIGHT tests=$($r.passed) production=NO_GO"
