[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)]
    [ValidateSet('codex', 'claude', 'grok', 'pi', 'all')]
    [string] $Client,

    [ValidateSet('project', 'user', 'local')]
    [string] $Scope = 'project',

    [string] $DllPath,
    [string] $ProjectRoot,
    [switch] $InstallPiAdapter
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Update-McpJson.ps1')
$mcpRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($DllPath)) {
    $pointerPath = Join-Path $mcpRoot 'artifacts\current.txt'
    $DllPath = if (Test-Path -LiteralPath $pointerPath -PathType Leaf) {
        (Get-Content -LiteralPath $pointerPath -Raw).Trim()
    } else {
        Join-Path $mcpRoot 'artifacts\current\mcp\OwlAgents.Mcp.dll'
    }
}
$DllPath = [IO.Path]::GetFullPath($DllPath)
$McpToolTimeoutSeconds = 7500
$McpRequestTimeoutMilliseconds = 7500000
if (-not (Test-Path -LiteralPath $DllPath -PathType Leaf)) {
    throw "Published server not found: $DllPath. Run Publish-OwlAgentsMcp.ps1 first."
}
if ([string]::IsNullOrWhiteSpace($ProjectRoot)) {
    $ProjectRoot = [IO.Path]::GetFullPath((Join-Path $mcpRoot '..\..'))
} else {
    $ProjectRoot = [IO.Path]::GetFullPath($ProjectRoot)
}

function Assert-Command([string] $Name) {
    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "Required CLI '$Name' was not found in PATH."
    }
}

function Invoke-RegistrationCommand(
    [string] $Target,
    [string] $Executable,
    [string[]] $Arguments
) {
    $display = "$Executable $($Arguments -join ' ')"
    if ($PSCmdlet.ShouldProcess($Target, $display)) {
        & $Executable @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "$Target registration failed with exit code $LASTEXITCODE."
        }
    }
}

# A new release changes the DLL path, and every client CLI rejects re-adding a name it
# already knows. Without this replacement the registration silently keeps the previous
# release and the published fix never reaches the client.
function Remove-ExistingServer(
    [string] $Executable,
    [string[]] $ProbeArguments,
    [string[]] $RemoveArguments,
    [string] $Pattern = ''
) {
    # Native CLIs print 'not found' to stderr. With $ErrorActionPreference Stop that
    # becomes a terminating NativeCommandError even when the probe is the expected miss.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $probe = & $Executable @ProbeArguments 2>$null | Out-String
        $exists = $LASTEXITCODE -eq 0 -and ([string]::IsNullOrWhiteSpace($Pattern) -or $probe -match $Pattern)
        if ($exists -and $PSCmdlet.ShouldProcess("$Executable MCP configuration", 'replace existing owl registration')) {
            $null = & $Executable @RemoveArguments 2>$null
            if ($LASTEXITCODE -ne 0) {
                throw "Unable to replace the existing $Executable owl registration."
            }
        }
    } finally {
        $ErrorActionPreference = $previous
    }
}

function Set-CodexToolTimeout {
    $configPath = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex\config.toml'
    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
        if ($WhatIfPreference) { return }
        throw "Codex registration did not create $configPath."
    }

    $content = Get-Content -LiteralPath $configPath -Raw
    $pattern = '(?ms)(^\[mcp_servers\.owl-agents\][^\r\n]*\r?\n)(.*?)(?=^\[|\z)'
    if (-not [regex]::IsMatch($content, $pattern)) {
        if ($WhatIfPreference) { return }
        throw 'Codex registration did not create [mcp_servers.owl-agents].'
    }

    $updated = [regex]::Replace($content, $pattern, {
        param($match)
        $body = [regex]::Replace(
            $match.Groups[2].Value,
            '(?m)^[ \t]*tool_timeout_sec[ \t]*=.*(?:\r?\n|$)',
            '')
        $body = $body.TrimEnd("`r", "`n")
        return $match.Groups[1].Value + $body +
            "`r`ntool_timeout_sec = $McpToolTimeoutSeconds`r`n`r`n"
    })

    if ($PSCmdlet.ShouldProcess($configPath, "Set owl-agents tool_timeout_sec=$McpToolTimeoutSeconds")) {
        [IO.File]::WriteAllText($configPath, $updated, [Text.UTF8Encoding]::new($false))
    }
}

function Register-Codex {
    Assert-Command 'codex'
    Remove-ExistingServer 'codex' @('mcp', 'get', 'owl-agents') @('mcp', 'remove', 'owl-agents')
    Invoke-RegistrationCommand 'Codex MCP configuration' 'codex' @(
        'mcp', 'add', 'owl-agents', '--', 'dotnet', $DllPath
    )
    Set-CodexToolTimeout
}

function Register-Claude {
    if ($Scope -eq 'project') {
        Update-McpJson -ConfigPath (Join-Path $ProjectRoot '.mcp.json') -ServerName 'owl-agents' -Properties ([ordered]@{
            type = 'stdio'
            command = 'dotnet'
            args = @($DllPath)
            protocolVersion = 'auto'
            directTools = $true
            requestTimeoutMs = $McpRequestTimeoutMilliseconds
        })
        return
    }
    Assert-Command 'claude'
    $claudeScope = if ($Scope -eq 'local') { 'local' } elseif ($Scope -eq 'user') { 'user' } else { 'project' }
    Remove-ExistingServer 'claude' @('mcp', 'get', 'owl-agents') @('mcp', 'remove', 'owl-agents', '--scope', $claudeScope)
    Invoke-RegistrationCommand 'Claude Code MCP configuration' 'claude' @(
        'mcp', 'add', '--transport', 'stdio', '--scope', $claudeScope,
        'owl-agents', '--', 'dotnet', $DllPath
    )
}

function Register-Grok {
    Assert-Command 'grok'
    $grokScope = if ($Scope -eq 'user') { 'user' } else { 'project' }
    Remove-ExistingServer 'grok' @('mcp', 'list') @('mcp', 'remove', 'owl-agents', '--scope', $grokScope) '(?m)^\s*owl-agents:'
    Invoke-RegistrationCommand 'Grok Build MCP configuration' 'grok' @(
        'mcp', 'add', '--transport', 'stdio', '--scope', $grokScope,
        'owl-agents', '--', 'dotnet', $DllPath
    )
}

function Test-PiAdapterInstalled {
    $packages = & pi list 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        throw 'Unable to inspect installed Pi packages.'
    }
    return $packages -match '(?m)^\s*npm:pi-mcp-adapter\s*$'
}

function Register-Pi {
    Assert-Command 'pi'
    $adapterInstalled = Test-PiAdapterInstalled
    if (-not $adapterInstalled) {
        if (-not $InstallPiAdapter) {
            throw "Pi requires pi-mcp-adapter. Re-run with -InstallPiAdapter or execute: pi install npm:pi-mcp-adapter"
        }

        Invoke-RegistrationCommand 'Pi package configuration' 'pi' @(
            'install', 'npm:pi-mcp-adapter'
        )
    }

    $configPath = if ($Scope -eq 'user') {
        Join-Path ([Environment]::GetFolderPath('UserProfile')) '.config\mcp\mcp.json'
    } else {
        Join-Path $ProjectRoot '.mcp.json'
    }
    $configPath = [IO.Path]::GetFullPath($configPath)

    $server = [ordered]@{
        type = 'stdio'
        command = 'dotnet'
        args = @($DllPath)
        protocolVersion = 'auto'
        directTools = $true
        requestTimeoutMs = $McpRequestTimeoutMilliseconds
    }
    Update-McpJson -ConfigPath $configPath -ServerName 'owl-agents' -Properties $server
}

$targets = if ($Client -eq 'all') { @('codex', 'claude', 'grok', 'pi') } else { @($Client) }
# claude and grok resolve the project scope from the current directory. Registering from
# anywhere else creates a second .mcp.json next to the caller and leaves the vault
# registration pointing at the previous release, so every client runs from the project root.
Push-Location -LiteralPath $ProjectRoot
try {
    foreach ($target in $targets) {
        switch ($target) {
            'codex' { Register-Codex }
            'claude' { Register-Claude }
            'grok' { Register-Grok }
            'pi' { Register-Pi }
        }
    }
}
finally {
    Pop-Location
}
