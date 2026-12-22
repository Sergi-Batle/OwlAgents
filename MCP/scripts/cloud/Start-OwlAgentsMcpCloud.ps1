#Requires -Version 5.1
<#
.SYNOPSIS
    Supervisa el host HTTP de OwlAgents.Mcp (127.0.0.1:5082) y lo relanza si se cae.

.DESCRIPTION
    Lo ejecuta la tarea OwlAgents-Mcp-Cloud-Autostart desde la carpeta instalada
    (por defecto C:\ProgramData\OwlAgents\cloud). Lee alli:
      cloud.settings.json  configuracion no secreta (app publicada, OAuth, origins)
      owl-local.dpapi      API key de OwlAgents.Api del owner, cifrada con DPAPI (CurrentUser)

    Idempotente: si /health ya responde, sale sin arrancar otra copia. Un mutex con nombre
    evita dos supervisores. Relee cloud.settings.json en cada vuelta, asi que basta con parar
    el proceso dotnet para que arranque la app nueva que haya dejado el instalador.

    Fail-closed: no arranca si falta la clave o la configuracion OAuth. El host nunca queda
    anonimo: AUTH_MODE es siempre oauth.

.PARAMETER Root
    Carpeta instalada con cloud.settings.json, owl-local.dpapi y las carpetas app-*.

.PARAMETER MaxLogMB
    Rota los logs a .1 al pasar de este tamano.
#>
[CmdletBinding()]
param(
    [string]$Root,
    [int]$MaxLogMB = 20
)

$ErrorActionPreference = 'Stop'
# $PSScriptRoot esta vacio en los defaults de param con Windows PowerShell 5.1 -File.
if (-not $Root) { $Root = Split-Path -Parent $MyInvocation.MyCommand.Path }

$settingsPath = Join-Path $Root 'cloud.settings.json'
$keyPath = Join-Path $Root 'owl-local.dpapi'
$logDir = Join-Path $Root 'logs'
$stdoutLog = Join-Path $logDir 'mcp-stdout.log'
$stderrLog = Join-Path $logDir 'mcp-stderr.log'
$supervisorLog = Join-Path $logDir 'supervisor.log'

New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Write-Log([string]$Message) {
    $line = '{0} {1}' -f ([DateTimeOffset]::Now.ToString('o')), $Message
    Write-Host $line
    try { Add-Content -LiteralPath $supervisorLog -Value $line -Encoding UTF8 } catch { }
}

function Step-LogFile([string]$Path) {
    if ((Test-Path -LiteralPath $Path) -and (Get-Item -LiteralPath $Path).Length -gt ($MaxLogMB * 1MB)) {
        Move-Item -LiteralPath $Path -Destination "$Path.1" -Force
    }
}

function Read-Settings {
    $s = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    foreach ($name in 'app', 'port', 'apiUrl', 'owner', 'authority', 'resource', 'scope', 'subject') {
        if ([string]::IsNullOrWhiteSpace([string]$s.$name)) { throw "cloud.settings.json no define '$name'." }
    }
    $dll = Join-Path (Join-Path $Root $s.app) 'OwlAgents.Mcp.dll'
    if (-not (Test-Path -LiteralPath $dll)) { throw "No existe la app publicada: $dll" }
    $s | Add-Member -NotePropertyName dll -NotePropertyValue $dll
    return $s
}

function Read-ApiKey {
    if (-not (Test-Path -LiteralPath $keyPath)) { throw "Falta la API key cifrada: $keyPath" }
    Add-Type -AssemblyName System.Security
    $bytes = [Security.Cryptography.ProtectedData]::Unprotect(
        [IO.File]::ReadAllBytes($keyPath), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    return [Text.Encoding]::UTF8.GetString($bytes)
}

function Test-Healthy([int]$Port) {
    try { return (Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 2).StatusCode -eq 200 }
    catch { return $false }
}

$settings = Read-Settings
if (Test-Healthy ([int]$settings.port)) {
    Write-Log 'El host ya responde en /health; nada que hacer.'
    exit 0
}

$mutex = New-Object System.Threading.Mutex($false, 'Local\OwlAgentsMcpCloudSupervisor')
if (-not $mutex.WaitOne(0)) {
    Write-Log 'Ya hay otro supervisor en marcha; salgo.'
    exit 0
}

$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
try {
    $failures = 0
    while ($true) {
        Step-LogFile $stdoutLog
        Step-LogFile $stderrLog
        Step-LogFile $supervisorLog

        try {
            $settings = Read-Settings
            $env:OWLAGENTS_API_KEY = Read-ApiKey
        }
        catch {
            $failures++
            $delay = [Math]::Min(300, 5 * [Math]::Pow(2, [Math]::Min($failures, 6)))
            Write-Log "Configuracion no valida ($($_.Exception.Message)); reintento en ${delay}s"
            Start-Sleep -Seconds $delay
            continue
        }

        $env:OWLAGENTS_MCP_TRANSPORT = 'http'
        $env:OWLAGENTS_MCP_HTTP_PORT = [string]$settings.port
        $env:OWLAGENTS_API_URL = $settings.apiUrl
        $env:OWLAGENTS_MCP_BACKEND_OWNER = $settings.owner
        $env:OWLAGENTS_MCP_FULL_ACCESS = if ($settings.fullAccess) { 'true' } else { 'false' }
        $env:OWLAGENTS_MCP_ALLOWED_WORKSPACE_IDS = @($settings.allowedWorkspaceIds) -join ','
        $env:OWLAGENTS_MCP_ALLOWED_AGENT_IDS = @($settings.allowedAgentIds) -join ','
        $env:OWLAGENTS_MCP_AUTH_MODE = 'oauth'
        $env:OWLAGENTS_MCP_OAUTH_AUTHORITY = $settings.authority
        $env:OWLAGENTS_MCP_OAUTH_RESOURCE = $settings.resource
        $env:OWLAGENTS_MCP_OAUTH_SCOPE = $settings.scope
        $env:OWLAGENTS_MCP_OAUTH_SUBJECT = $settings.subject
        $env:OWLAGENTS_MCP_ALLOWED_ORIGINS = [string]$settings.origins

        # Profiles are optional; leave an operator-supplied catalog untouched.
        if (-not $env:OWLAGENTS_MCP_PROFILES) {
            $candidate = Join-Path $Root 'profiles.yaml'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $env:OWLAGENTS_MCP_PROFILES = $candidate }
        }

        Write-Log "Arrancando $($settings.dll) en 127.0.0.1:$($settings.port)"
        $started = Get-Date
        # La redireccion de cmd conserva el UTF-8 del host (PowerShell 5.1 lo recodificaria).
        & cmd.exe /d /c "`"$dotnet`" `"$($settings.dll)`" >> `"$stdoutLog`" 2>> `"$stderrLog`""
        $code = $LASTEXITCODE
        $uptime = [int]((Get-Date) - $started).TotalSeconds

        if ($uptime -ge 60) { $failures = 0 } else { $failures++ }
        $delay = if ($failures -eq 0) { 5 } else { [Math]::Min(300, 5 * [Math]::Pow(2, [Math]::Min($failures, 6))) }
        Write-Log "OwlAgents.Mcp salio con $code tras ${uptime}s; relanzo en ${delay}s"
        Start-Sleep -Seconds $delay
    }
}
finally {
    $mutex.ReleaseMutex()
    $mutex.Dispose()
}
