# Regresion de rutas tras separar OwlAgents del antiguo arbol .NET.
# Solo lectura: no publica, no registra tareas y no detiene sesiones.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'

function Read-ScriptAst([string]$name) {
    $path = Join-Path $PSScriptRoot $name
    $tokens = $null
    $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count -gt 0) { throw "Errores de sintaxis en ${name}: $parseErrors" }
    if ($ast.Extent.Text -match '\\Owl\\\.NET\\OwlAgents') {
        throw "Ruta legacy en $name"
    }
    return $ast
}

function Get-Assignment($ast, [string]$name) {
    $assignments = @($ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left -is [System.Management.Automation.Language.VariableExpressionAst] -and
        $node.Left.VariablePath.UserPath -eq $name
    }, $true))
    if ($assignments.Count -ne 1) { throw "Se esperaba una asignacion de '$name'" }
    return $assignments[0].Right.Extent.Text
}

$start = Read-ScriptAst 'start-owlagents-api.ps1'
$install = Read-ScriptAst 'apply-owlagents-deploy-fix.ps1'
$release = Read-ScriptAst 'start-release-api.ps1'
$null = Read-ScriptAst 'deploy-owlagents-api.ps1'

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$project = Join-Path $repo 'API/OwlAgents.Api/OwlAgents.Api.csproj'
if ((Get-Assignment $start 'project') -ne "Join-Path `$Repository 'API/OwlAgents.Api/OwlAgents.Api.csproj'") { throw 'Unexpected launcher project path' }
if (-not (Test-Path $project -PathType Leaf)) { throw "Proyecto inexistente: $project" }
if ((Get-Assignment $install 'buildDir') -ne '$PSScriptRoot') {
    throw 'El instalador debe copiar los scripts de su propio directorio'
}

$deploy = Get-Assignment $start 'deploy'
if ($deploy -ne "Join-Path `$InstallRoot 'app'" -or (Get-Assignment $release 'root') -ne $deploy) {
    throw 'Autostart y arranque manual deben usar el mismo deploy aislado'
}
if ((Get-Assignment $start 'exe') -ne "Join-Path `$deploy 'OwlAgents.Api.exe'" -or
    (Get-Assignment $release 'exe') -ne "Join-Path `$root 'OwlAgents.Api.exe'") {
    throw 'La API debe arrancar desde el deploy, nunca desde bin del repo'
}
Write-Output 'PASS: sintaxis, rutas sin .NET, proyecto existente, instalador relativo y deploy aislado.'
