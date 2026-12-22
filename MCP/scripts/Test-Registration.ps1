[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Update-McpJson.ps1')
$register = Join-Path $PSScriptRoot 'Register-OwlAgentsMcp.ps1'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('owl-registration-' + [guid]::NewGuid())
$null = [IO.Directory]::CreateDirectory($testRoot)
$dll = Join-Path $testRoot 'server.dll'
[IO.File]::WriteAllText($dll, '')
$config = Join-Path $testRoot '.mcp.json'
$utf8 = [Text.UTF8Encoding]::new($false)
function Assert-Equal($actual, $expected, [string] $message) {
    if ($actual -cne $expected) { throw $message }
}
# Exercise the real registration entry point; the Pi inventory is the only CLI stub.
function pi { $global:LASTEXITCODE = 0; 'npm:pi-mcp-adapter' }
try {
    $fixture = @'
{
  "custom": {"text": "escaped \" } [", "value": null},
  "mcpServers": {
    "other": { "args": [1, {"keep": true}] },
    "owl-agents": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["OLD"],
      "protocolVersion": "auto",
      "directTools": true,
      "requestTimeoutMs": 7500000,
      "searchKeywords": ["sesiones", "año"],
      "env": {"LOCAL_SETTING": "keep"},
      "custom": {"deep": [{"keep": false}]}
    }
  }
}
'@
    foreach ($client in 'claude', 'pi') {
        foreach ($newline in "`n", "`r`n") {
            $original = ($fixture -replace '\r?\n', $newline) + $newline
            [IO.File]::WriteAllText($config, $original, $utf8)
            & $register -Client $client -ProjectRoot $testRoot -DllPath $dll -WhatIf
            Assert-Equal ([IO.File]::ReadAllText($config)) $original "$client -WhatIf changed configuration"
            & $register -Client $client -ProjectRoot $testRoot -DllPath $dll
            $expected = $original.Replace('["OLD"]', (ConvertTo-Json -InputObject @($dll) -Compress))
            Assert-Equal ([IO.File]::ReadAllText($config)) $expected "$client changed unrelated bytes"
            & $register -Client $client -ProjectRoot $testRoot -DllPath $dll
            Assert-Equal ([IO.File]::ReadAllText($config)) $expected "$client is not idempotent"
        }
    }
    foreach ($original in '{}', '{"mcpServers":{}}', '{"mcpServers":{"owl-agents":{}}}', "{`n  `"keep`": true`n}`n") {
        [IO.File]::WriteAllText($config, $original, $utf8)
        & $register -Client claude -ProjectRoot $testRoot -DllPath $dll
        $server = (Get-Content -LiteralPath $config -Raw | ConvertFrom-Json).mcpServers.'owl-agents'
        Assert-Equal $server.type 'stdio' 'Missing stdio type'
        Assert-Equal $server.args[0] $dll 'Missing DLL argument'
    }
    # Existing array formatting and UTF-8 BOM must survive an unchanged update.
    $original = "{`"mcpServers`":{`"owl-agents`":{`"args`": [ `"same`" ]}}}`r`n"
    [IO.File]::WriteAllText($config, $original, [Text.UTF8Encoding]::new($true))
    Update-McpJson $config 'owl-agents' ([ordered]@{ args = @('same'); type = 'stdio' })
    $bytes = [IO.File]::ReadAllBytes($config)
    if ($bytes[0] -ne 239 -or -not ([IO.File]::ReadAllText($config)).Contains('[ "same" ]')) {
        throw 'BOM or unchanged array formatting lost'
    }
    foreach ($original in '{broken', '{"mcpServers":null}') {
        [IO.File]::WriteAllText($config, $original, $utf8)
        $failed = $false
        try { & $register -Client claude -ProjectRoot $testRoot -DllPath $dll } catch { $failed = $true }
        if (-not $failed) { throw 'Malformed configuration accepted' }
        Assert-Equal ([IO.File]::ReadAllText($config)) $original 'Malformed configuration overwritten'
    }
    Write-Output 'PASS: Claude/Pi registration, metadata, exact formatting, LF/CRLF, BOM, idempotency, WhatIf, missing properties and malformed JSON.'
} finally {
    $resolved = [IO.Path]::GetFullPath($testRoot)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (-not $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe test cleanup path' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
