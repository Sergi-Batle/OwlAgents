# Execute isolated copies of the actual launchers. Never publish or stop the live API.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('owl-autostart-' + [guid]::NewGuid())
$null = [IO.Directory]::CreateDirectory($testRoot)
$utf8 = [Text.UTF8Encoding]::new($false)
$powershell = "$env:windir\System32\WindowsPowerShell\v1.0\powershell.exe"
try {
    $start = Join-Path $testRoot 'start-owlagents-api.ps1'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'start-owlagents-api.ps1') -Destination $start
    $output = & $powershell -NoProfile -ExecutionPolicy Bypass -File $start -Repository (Join-Path $testRoot 'missing-repo') -InstallRoot $testRoot 2>&1
    if ($LASTEXITCODE -ne 2) { throw "Missing repo must exit 2, got $LASTEXITCODE" }
    $logs = @(Get-ChildItem -LiteralPath (Join-Path $testRoot 'logs') -Filter '*.log')
    if ($logs.Count -ne 1) { throw 'Missing startup log' }
    $log = [IO.File]::ReadAllText($logs[0].FullName)
    if ($log -notmatch 'Starting OwlAgents' -or $log -notmatch 'Missing project:') { throw 'Missing diagnostic context' }

    # The GUI wrapper must wait and propagate success AND nonzero child exit codes.
    $vbs = Join-Path $testRoot 'hidden.vbs'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'start-owlagents-api-hidden.vbs') -Destination $vbs
    foreach ($expected in 0, 2, 7) {
        [IO.File]::WriteAllText($start, "exit $expected", $utf8)
        $process = Start-Process -FilePath "$env:windir\System32\wscript.exe" -ArgumentList "//B //Nologo `"$vbs`"" -WindowStyle Hidden -PassThru
        if (-not $process.WaitForExit(15000)) { $process.Kill(); throw 'Wrapper did not exit' }
        if ($process.ExitCode -ne $expected) { throw "Wrapper returned $($process.ExitCode), expected $expected" }
        $process.Dispose()
    }
    Write-Output 'PASS: missing repo logs startup and exits 2; hidden launcher propagates exit codes 0, 2 and 7.'
} finally {
    $resolved = [IO.Path]::GetFullPath($testRoot)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (-not $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe test cleanup path' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
