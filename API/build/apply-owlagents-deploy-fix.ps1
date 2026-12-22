# Install the Windows launchers and register tasks for the current user.
[CmdletBinding(SupportsShouldProcess)]
param([switch]$Start)
$ErrorActionPreference = 'Stop'
$buildDir = $PSScriptRoot
$repo = [IO.Path]::GetFullPath((Join-Path $buildDir '../..'))
$programData = Join-Path $env:ProgramData 'OwlAgents'
if (-not $PSCmdlet.ShouldProcess($programData, 'Install OwlAgents launchers and scheduled tasks')) { return }
$null = New-Item -ItemType Directory -Force -Path $programData
foreach ($name in 'start-owlagents-api.ps1', 'start-owlagents-api-hidden.vbs', 'deploy-owlagents-api.ps1') {
    Copy-Item -LiteralPath (Join-Path $buildDir $name) -Destination (Join-Path $programData $name) -Force
}
[IO.File]::WriteAllText((Join-Path $programData 'repository.txt'), $repo)
$user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$launcher = Join-Path $programData 'start-owlagents-api-hidden.vbs'
$deploy = Join-Path $programData 'deploy-owlagents-api.ps1'
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 0) -StartWhenAvailable
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$autostart = New-ScheduledTaskAction -Execute 'wscript.exe' -Argument ('//B //Nologo "{0}"' -f $launcher)
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
Register-ScheduledTask -TaskName 'OwlAgents-Api-Autostart' -Action $autostart -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
$redeploy = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ('-NoProfile -WindowStyle Hidden -File "{0}"' -f $deploy)
Register-ScheduledTask -TaskName 'Owl_Agents_Deploy' -Action $redeploy -Principal $principal -Settings $settings -Force | Out-Null
if ($Start) { Start-ScheduledTask -TaskName 'OwlAgents-Api-Autostart' }
