#Requires -Version 5.1
<#
.SYNOPSIS
    Publica (On), retira (Off) o muestra (Status) el handler "/" de Tailscale Funnel 443 hacia
    OwlAgents.Mcp en 127.0.0.1:5082.

.DESCRIPTION
    Changes only the root handler; does not shut down other paths on port 443.

    -State On es fail-closed: no publica si /health no responde, si una peticion MCP sin token no
    devuelve 401 con WWW-Authenticate o si la metadata anuncia otro resource.

.EXAMPLE
    .\Set-OwlAgentsMcpFunnel.ps1 -State On -Resource 'https://owlagents.example.com/mcp'
#>
[CmdletBinding()]
param(
    [ValidateSet('On', 'Off', 'Status')]
    [string]$State = 'Status',
    [string]$Resource,
    [int]$Port = 5082
)

$ErrorActionPreference = 'Stop'
$backend = "http://127.0.0.1:$Port"

function Assert-McpLocked {
    try { $healthy = (Invoke-WebRequest -UseBasicParsing -Uri "$backend/health" -TimeoutSec 3).StatusCode -eq 200 }
    catch { $healthy = $false }
    if (-not $healthy) { throw "OwlAgents.Mcp no responde en $backend/health. Arrancar antes OwlAgents-Mcp-Cloud-Autostart." }

    $body = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"preflight","version":"0"}}}'
    $status = $null; $www = $null
    try {
        $r = Invoke-WebRequest -UseBasicParsing -Method Post -Uri "$backend/mcp" -Body $body -ContentType 'application/json' `
            -Headers @{ Accept = 'application/json, text/event-stream' } -TimeoutSec 5
        $status = [int]$r.StatusCode
    }
    catch {
        $resp = $_.Exception.Response
        if (-not $resp) { throw }
        $status = [int]$resp.StatusCode
        $www = $resp.Headers['WWW-Authenticate']
    }
    if ($status -ne 401 -or $www -notmatch 'resource_metadata=') {
        throw "No publico: /mcp sin token devolvio HTTP $status (se esperaba 401 con WWW-Authenticate de OAuth)."
    }

    $prm = Invoke-RestMethod -Uri "$backend/.well-known/oauth-protected-resource/mcp" -TimeoutSec 5
    if ($prm.resource -ne $Resource) {
        throw "No publico: la metadata anuncia '$($prm.resource)' y se esperaba '$Resource'."
    }
    Write-Host "Preflight OK: 401 sin token, resource $Resource"
}

switch ($State) {
    'On' {
        if (-not $Resource) { throw 'Specify the public OAuth resource explicitly with -Resource.' }
        Assert-McpLocked
        & tailscale funnel --bg --yes --https=443 --set-path=/ $backend
        if ($LASTEXITCODE -ne 0) { throw "tailscale funnel fallo (exit $LASTEXITCODE)" }
    }
    'Off' {
        # Turn off only the root handler.
        & tailscale funnel --https=443 --set-path=/ off
        if ($LASTEXITCODE -ne 0) { Write-Warning "tailscale funnel off fallo (exit $LASTEXITCODE)" }
    }
}

& tailscale funnel status
