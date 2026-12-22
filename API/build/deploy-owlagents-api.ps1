# deploy-owlagents-api.ps1
# Redeploy EN CALIENTE de OwlAgents.Api tras cambiar codigo del backend.
# Detiene la instancia viva (que bloquea C:\ProgramData\OwlAgents\app) y re-lanza la tarea de autostart,
# que re-publica la copia nueva y la arranca. Pensado para ejecutarse ELEVADO (tarea 'Owl_Agents_Deploy',
# schtasks /RUN sin UAC) porque el proceso corre con privilegios altos y hay que poder pararlo.
$ErrorActionPreference = 'Continue'

$logDir = 'C:\ProgramData\OwlAgents\logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$log = Join-Path $logDir ("deploy-{0}.log" -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
function Log($m) { "[{0}] {1}" -f (Get-Date -Format o), $m | Tee-Object -FilePath $log -Append }

# Capturar identidad y terminar TODO el arbol propio: tambien los cmd->node de Pi y sus MCP.
# Un app-server con padre ausente puede pertenecer a otro cliente; no es prueba de propiedad.
$apiProcesses = @(Get-CimInstance Win32_Process -Filter "Name='OwlAgents.Api.exe'" |
    Where-Object { $_.ExecutablePath -eq 'C:\ProgramData\OwlAgents\app\OwlAgents.Api.exe' })

foreach ($api in $apiProcesses) {
    $live = Get-CimInstance Win32_Process -Filter "ProcessId=$($api.ProcessId)" -ErrorAction SilentlyContinue
    if ($live -and $live.Name -eq $api.Name -and $live.CreationDate -eq $api.CreationDate) {
        Log "stop OwlAgents tree pid=$($api.ProcessId)"
        taskkill /PID $api.ProcessId /T /F *>> $log 2>&1
        if ($LASTEXITCODE -ne 0) {
            Log 'No se pudo terminar el arbol de OwlAgents; deploy cancelado.'
            exit 1
        }
    }
}
Log "stop OwlAgents-Api-Autostart"
schtasks /End /TN "OwlAgents-Api-Autostart" *>> $log

# Espera a que se libere el bloqueo de $deploy antes de re-publicar.
for ($i = 0; $i -lt 15 -and (Get-Process OwlAgents.Api -ErrorAction SilentlyContinue); $i++) { Start-Sleep 1 }

Log "restart autostart (republica y arranca la copia nueva)"
schtasks /Run /TN "OwlAgents-Api-Autostart" *>> $log
Log "deploy done exit=$LASTEXITCODE"
