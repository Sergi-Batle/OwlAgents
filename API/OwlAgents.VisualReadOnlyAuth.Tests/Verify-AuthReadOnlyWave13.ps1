param([string]$Root = '', [string]$Baseline = '')
$ErrorActionPreference = 'Stop'
if (-not $Root) { Write-Output 'DISABLED_BY_DEFAULT'; exit 2 }
$temp = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$Root = [IO.Path]::GetFullPath($Root)
if (-not $Root.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -or
    (Split-Path $Root -Leaf) -notmatch '^owlagents-auth-readonly-wave13-[0-9a-f]{32}$') { throw 'Own TEMP auth evidence required' }
$r = Get-Content (Join-Path $Root 'results.json') -Raw | ConvertFrom-Json
$e = Get-Content (Join-Path $Root 'execution.json') -Raw | ConvertFrom-Json
if ($r.scope -cne 'AUTH_READONLY_WAVE13_ORIGINAL_HANDLER_FAKE_STORES_TESTSERVER' -or $r.failed -ne 0 -or $r.skipped -ne 0 -or
    -not $e.completed -or $e.sourceDrift) { throw 'Incomplete/failed read-only auth evidence' }
foreach ($gate in @('p0', 'os', 'demo')) { if ($r.$gate -cne 'NO_GO') { throw "Gate $gate must stay NO_GO" } }
if ($r.mutations -cne 'NO_GO_FOR_MUTATIONS') { throw 'Mutation gate must stay NO_GO_FOR_MUTATIONS' }
# Visual reads must record zero LastSeen DML; the normal-endpoint record must record a NON-zero
# Touch, so a run that silently stopped touching ordinary routes is not accepted either.
function Touches($record) {
    $names = $record.PSObject.Properties.Name
    if ($names -contains 'dmlTouches') { return [int]$record.dmlTouches }
    if ($names -contains 'touches') { return [int]$record.touches }
    return $null
}
$visual = @($r.evidence | Where-Object { $_.scenario -cne 'normal_auth_preserved' -and $null -ne (Touches $_) })
$normal = @($r.evidence | Where-Object { $_.scenario -ceq 'normal_auth_preserved' })
if ($visual.Count -eq 0) { throw 'Visual read-only DML evidence missing' }
if (@($visual | Where-Object { (Touches $_) -ne 0 }).Count -ne 0) { throw 'A visual read-only scenario attempted LastSeen DML' }
if ($normal.Count -ne 1 -or (Touches $normal[0]) -le 0) { throw 'Normal-endpoint best-effort Touch evidence missing' }
$sqlRecords = @($r.evidence | Where-Object { $_.PSObject.Properties.Name -contains 'realSqlOpens' })
if (@($sqlRecords | Where-Object { $_.realSqlOpens -ne 0 }).Count -ne 0) { throw 'A scenario opened a real SQL connection' }
$p = Get-Process -Id $r.processId -ErrorAction SilentlyContinue
$created = ([datetime]$r.creationDateUtc).ToUniversalTime()
$alive = $null -ne $p -and $p.StartTime.ToUniversalTime().Ticks -eq $created.Ticks
if ($alive) { throw 'Original auth runner still alive; no process termination authorized' }
$before = Get-Content (Join-Path $Root 'source-before.json') -Raw | ConvertFrom-Json -AsHashtable
$after = Get-Content (Join-Path $Root 'source-after.json') -Raw | ConvertFrom-Json -AsHashtable
if ($before.Count -ne $after.Count -or @($before.Keys | Where-Object { $before[$_] -cne $after[$_] }).Count -ne 0) { throw 'Manifest drift' }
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
    # Wave13 owns ONLY the api-key authority seam plus its own test project; nothing else may move.
    $allowed = @('API/AGENTS_API.md', 'API/OwlAgents.Api/Agents/AgentApiKeyHandler.cs', 'API/OwlAgents.Api/Program.cs')
    if (@($changed | Where-Object { $_ -cnotin $allowed -and $_ -notlike 'API/OwlAgents.VisualReadOnlyAuth.Tests/*' }).Count -ne 0) {
        throw 'Unexpected protected source change'
    }
    $sourceVerification = [ordered]@{ originalFiles = $original.Count; unchanged = $original.Count - $changed.Count; changed = $changed }
}
$regression = [ordered]@{}
foreach ($file in @('metadata-results.json', 'legacy-api-results.json')) {
    $path = Join-Path $Root $file
    if (Test-Path $path) {
        $suite = Get-Content $path -Raw | ConvertFrom-Json
        # Older suites do not report a skipped count; absent is not the same as non-zero.
        $skipped = if ($suite.PSObject.Properties.Name -contains 'skipped') { [int]$suite.skipped } else { 0 }
        if ($suite.failed -ne 0 -or $skipped -ne 0) { throw "Regression suite $file not green" }
        $regression[$file] = [ordered]@{ passed = $suite.passed; failed = $suite.failed; skipped = $skipped }
    }
}
$hashes = [ordered]@{}
foreach ($file in @('results.json', 'execution.json', 'metadata-results.json', 'legacy-api-results.json', 'source-before.json', 'source-after.json')) {
    $path = Join-Path $Root $file
    if (Test-Path $path) { $hashes[$file] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }
}
[ordered]@{ schema = 'owl.visual.auth-readonly-postflight/v1'; verifiedUtc = [datetime]::UtcNow;
    result = 'PASS_OFFLINE_READONLY_AUTH_ONLY'; p0 = 'NO_GO'; os = 'NO_GO'; demo = 'NO_GO'; mutations = 'NO_GO_FOR_MUTATIONS';
    passed = $r.passed; failed = $r.failed; skipped = $r.skipped; scope = $r.scope;
    visualReadDmlTouches = 0; dmlEvidenceRecords = $dml.Count;
    sourceVerification = $sourceVerification; regression = $regression;
    processId = $r.processId; creationDateUtc = $created; sameInstanceAlive = $alive;
    productiveApiQueried = $false; realSqlOpened = $false; artifacts = $hashes; root = $Root } | ConvertTo-Json -Depth 8 |
    Set-Content (Join-Path $Root 'verification.json') -Encoding utf8
Write-Output "PASS_OFFLINE_POSTFLIGHT tests=$($r.passed) visualDml=0 production=NO_GO"
