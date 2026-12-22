param([string]$Root = '', [string]$Baseline = '')
$ErrorActionPreference = 'Stop'
if (-not $Root) { Write-Output 'DISABLED_BY_DEFAULT'; exit 2 }
$tempPrefix = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$Root = [IO.Path]::GetFullPath($Root)
if (-not $Root.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase) -or
    (Split-Path $Root -Leaf) -notmatch '^owlagents-interop-wave9-[0-9a-f]{32}$') { throw 'Own TEMP evidence root required' }
$r = Get-Content -LiteralPath (Join-Path $Root 'results.json') -Raw | ConvertFrom-Json
$e = Get-Content -LiteralPath (Join-Path $Root 'execution.json') -Raw | ConvertFrom-Json
$b = Get-Content -LiteralPath (Join-Path $Root 'build.json') -Raw | ConvertFrom-Json
if ($r.scope -cne 'WAVE9_PRIVATE_PROCESS_FIXTURE_INTEROP_ONLY' -or $r.failed -ne 0 -or $r.skipped -ne 0 -or
    $r.childCleanups.Count -ne $r.tests.Count -or -not $e.completed -or $e.sourceDrift) { throw 'Incomplete/failed evidence is not a PASS' }
$all = @([pscustomobject]@{ processId = $r.processId; creationDateUtc = $r.creationDateUtc }) + @($r.childCleanups)
$identities = foreach ($identity in $all) {
    $p = Get-Process -Id $identity.processId -ErrorAction SilentlyContinue
    # Cast ConvertFrom-Json DateTime directly: never culture-roundtrip its display string.
    $expected = ([datetime]$identity.creationDateUtc).ToUniversalTime()
    $matching = $null -ne $p -and $p.StartTime.ToUniversalTime().Ticks -eq $expected.Ticks
    [ordered]@{ processId = $identity.processId; creationDateUtc = $expected; sameInstanceAlive = $matching;
        state = $(if ($null -eq $p) { 'ABSENT' } elseif ($matching) { 'MATCHING_ALIVE' } else { 'PID_REUSED_NOT_TOUCHED' }) }
}
$boots = @($r.childCleanups | Where-Object bootstrapped)
if (@($identities | Where-Object sameInstanceAlive).Count -ne 0 -or
    @($r.childCleanups | Where-Object { -not $_.exited -or $_.secretLeak -or $_.stderrBytes -ne 0 }).Count -ne 0 -or
    @($boots | Where-Object { -not $_.listenerClosed -or -not $_.portClosedAfterExit }).Count -ne 0) { throw 'Original child identity/cleanup not verified' }
$before = (Get-FileHash (Join-Path $Root 'source-before.json') -Algorithm SHA256).Hash
$after = (Get-FileHash (Join-Path $Root 'source-after.json') -Algorithm SHA256).Hash
if ($before -cne $after -or (Get-FileHash -LiteralPath $b.hostDll -Algorithm SHA256).Hash.ToLowerInvariant() -cne $b.hostSha256) {
    throw 'Source manifest or built executable integrity mismatch'
}
$sourceVerification = $null
if ($Baseline) {
    $Baseline = [IO.Path]::GetFullPath($Baseline)
    if (-not $Baseline.StartsWith($tempPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Baseline must be our TEMP evidence' }
    $repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
    $originals = Get-Content -LiteralPath $Baseline -Raw | ConvertFrom-Json -AsHashtable
    $changed = @($originals.Keys | Sort-Object | Where-Object {
        (Get-FileHash -LiteralPath (Join-Path $repo $_) -Algorithm SHA256).Hash.ToLowerInvariant() -cne $originals[$_]
    })
    if (@($changed | Where-Object { $_ -cne 'API/OwlAgents.VisualCoordinatorIngress.Tests/OwlAgents.VisualCoordinatorIngress.Tests.csproj' }).Count -ne 0) {
        throw 'Protected source drift: no production/source exception authorized in Wave9'
    }
    $sourceVerification = [ordered]@{ originalFiles = $originals.Count; unchanged = $originals.Count - $changed.Count; changed = $changed }
}
$artifacts = [ordered]@{}
foreach ($file in @('results.json', 'execution.json', 'build.json', 'schema-validation.json', 'wave8-results.json')) {
    $path = Join-Path $Root $file
    if (Test-Path -LiteralPath $path) { $artifacts[$file] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }
}
$report = [ordered]@{ schema = 'owl.visual.fixture-interop-postflight/v1'; verifiedUtc = [datetime]::UtcNow;
    result = 'PASS_SYNTHETIC_PROCESS_INTEROP_ONLY'; production = 'NO_GO'; mutations = 'NO_GO_FOR_MUTATIONS';
    passed = $r.passed; failed = $r.failed; originalIdentities = @($identities); ownListenersClosedByHostAndParent = $boots.Count;
    sourceVerification = $sourceVerification; artifacts = $artifacts; root = $Root }
$report | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $Root 'postflight.json') -Encoding utf8
Write-Output "PASS_POSTFLIGHT identities=$($identities.Count) listeners=$($boots.Count) production=NO_GO"
