#Requires -Version 5.1
<#
.SYNOPSIS
    Instala o actualiza el host HTTP de OwlAgents.Mcp (127.0.0.1:5082) y su tarea de inicio.

.DESCRIPTION
    - Copia la release actual (artifacts\current\mcp) a <Root>\app-<release>, para que publicar
      el MCP stdio no toque el binario que esta sirviendo el host cloud.
    - Copia el supervisor y su lanzador oculto a <Root>.
    - Escribe <Root>\cloud.settings.json (sin secretos).
    - Con -ApiKey, cifra la API key de OwlAgents.Api con DPAPI (CurrentUser) en owl-local.dpapi.
    - Registra OwlAgents-Mcp-Cloud-Autostart: al iniciar sesion, usuario actual, RunLevel Limited.
    - Con -Start, arranca la tarea o, si el host ya corre, para su dotnet para que el supervisor
      lo relance con la configuracion nueva.

    No toca Tailscale: publicar el host es Set-OwlAgentsMcpFunnel.ps1. Ejecutar sin elevar.

.PARAMETER Subject
    Exact subject claim of the authorized identity from your OAuth provider.

.PARAMETER ApiKey
    API key de un cliente de OwlAgents.Api cuyo owner es -Owner. Solo hace falta la primera vez
    o al rotarla; si se omite, se conserva owl-local.dpapi.

.EXAMPLE
    .\Install-OwlAgentsMcpCloud.ps1 -Authority 'https://auth.example.com/' -Resource 'https://owlagents.example.com/mcp' -Subject 'example-subject' -AllowedWorkspaceIds 'example' -AllowedAgentIds 1 -ApiKey (Read-Host -AsSecureString)
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Subject,
    [securestring]$ApiKey,
    [string]$Root = 'C:\ProgramData\OwlAgents\cloud',
    [Parameter(Mandatory)][string]$Authority,
    [Parameter(Mandatory)][string]$Resource,
    [string]$Scope = 'owlagents',
    [string]$Owner = 'owl',
    [string]$ApiUrl = 'http://127.0.0.1:5081',
    [string]$Origins = '',
    [int]$Port = 5082,
    [string[]]$AllowedWorkspaceIds = @(),
    [int[]]$AllowedAgentIds = @(),
    [switch]$FullAccess,
    [switch]$Start
)

$ErrorActionPreference = 'Stop'
if (-not $FullAccess -and (-not $AllowedWorkspaceIds -or -not $AllowedAgentIds)) {
    throw 'Specify workspace and agent allowlists, or explicitly opt in with -FullAccess.'
}
if ($FullAccess -and ($AllowedWorkspaceIds -or $AllowedAgentIds)) {
    throw 'Full access cannot be combined with allowlists.'
}
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectRoot = Split-Path -Parent (Split-Path -Parent $scriptDir)
$taskName = 'OwlAgents-Mcp-Cloud-Autostart'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Ejecutar sin elevar: la clave DPAPI y la tarea son del usuario normal.'
}

# 1. Release actual -> app-<release>
$current = Get-Item -LiteralPath (Join-Path $projectRoot 'artifacts\current')
$release = if ($current.Target) { Split-Path -Leaf ([string]@($current.Target)[0]) } else { throw 'artifacts\current no es una junction.' }
$source = Join-Path $current.FullName 'mcp'
if (-not (Test-Path -LiteralPath (Join-Path $source 'OwlAgents.Mcp.dll'))) { throw "No hay OwlAgents.Mcp.dll en $source" }
$app = "app-$release"
$target = Join-Path $Root $app
New-Item -ItemType Directory -Force -Path $Root | Out-Null
if (-not (Test-Path -LiteralPath (Join-Path $target 'OwlAgents.Mcp.dll'))) {
    & robocopy.exe $source $target /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy fallo copiando $source (exit $LASTEXITCODE)" }
    Write-Host "Copiada la release $release a $target"
}

# 2. Supervisor y lanzador
foreach ($file in 'Start-OwlAgentsMcpCloud.ps1', 'Start-OwlAgentsMcpCloud-Hidden.vbs') {
    Copy-Item -LiteralPath (Join-Path $scriptDir $file) -Destination (Join-Path $Root $file) -Force
}

# 3. Configuracion sin secretos
$settings = [ordered]@{
    app = $app; port = $Port; apiUrl = $ApiUrl; owner = $Owner; fullAccess = [bool]$FullAccess
    allowedWorkspaceIds = $AllowedWorkspaceIds; allowedAgentIds = $AllowedAgentIds
    authority = $Authority; resource = $Resource; scope = $Scope; subject = $Subject; origins = $Origins
}
[IO.File]::WriteAllText((Join-Path $Root 'cloud.settings.json'), ($settings | ConvertTo-Json) + [Environment]::NewLine,
    [Text.UTF8Encoding]::new($false))

# 4. API key cifrada
$keyPath = Join-Path $Root 'owl-local.dpapi'
if ($ApiKey) {
    Add-Type -AssemblyName System.Security
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($ApiKey)
    try { $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    $protected = [Security.Cryptography.ProtectedData]::Protect(
        [Text.Encoding]::UTF8.GetBytes($plain), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    [IO.File]::WriteAllBytes($keyPath, $protected)
    Write-Host "API key cifrada en $keyPath"
}
elseif (-not (Test-Path -LiteralPath $keyPath)) {
    throw "Falta $keyPath. Pasar -ApiKey con la clave de un cliente de OwlAgents.Api del owner '$Owner'."
}

# 5. Tarea de inicio
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$vbs = Join-Path $Root 'Start-OwlAgentsMcpCloud-Hidden.vbs'
$action = New-ScheduledTaskAction -Execute 'wscript.exe' -Argument "//B //Nologo `"$vbs`"" -WorkingDirectory $Root
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$taskPrincipal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$taskSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $taskPrincipal -Settings $taskSettings `
    -Description "OwlAgents.Mcp HTTP (OAuth Auth0) en 127.0.0.1:$Port, publicado por Tailscale Funnel en $Resource." `
    -Force | Out-Null
Write-Host "Registrada $taskName (RunLevel Limited, usuario $user)"

# 6. Arranque o relanzamiento
if ($Start) {
    $running = @(Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains("$Root\app-") })
    if ($running) {
        $running | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
        Write-Host 'Parado el host anterior; el supervisor lo relanza con la configuracion nueva.'
    }
    else {
        Start-ScheduledTask -TaskName $taskName
        Write-Host "Arrancada $taskName"
    }
}
