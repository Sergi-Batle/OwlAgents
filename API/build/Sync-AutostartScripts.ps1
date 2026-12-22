#Requires -RunAsAdministrator
# Update installed launchers and deploy script. Does not publish, restart, or re-register tasks.
[CmdletBinding(SupportsShouldProcess)]
param()
$ErrorActionPreference = 'Stop'
$destination = 'C:\ProgramData\OwlAgents'
foreach ($name in 'start-owlagents-api.ps1', 'start-owlagents-api-hidden.vbs', 'deploy-owlagents-api.ps1') {
    $source = Join-Path $PSScriptRoot $name
    $target = Join-Path $destination $name
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing source: $source" }
    if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { throw "Missing installed launcher: $target" }
}
foreach ($name in 'start-owlagents-api.ps1', 'start-owlagents-api-hidden.vbs', 'deploy-owlagents-api.ps1') {
    $source = Join-Path $PSScriptRoot $name
    $target = Join-Path $destination $name
    if ((Get-FileHash -LiteralPath $source).Hash -eq (Get-FileHash -LiteralPath $target).Hash) { continue }
    if ($PSCmdlet.ShouldProcess($target, 'Synchronize installed OwlAgents launcher')) {
        Copy-Item -LiteralPath $source -Destination $target -Force
        if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $target).Hash) {
            throw "Installed launcher verification failed: $target"
        }
    }
}
Write-Output 'OwlAgents launchers and deploy script synchronized; running API unchanged.'
