# Build and run the Windows deployment from a checkout. Can also run from the installed launcher.
[CmdletBinding()]
param([string]$Repository, [string]$InstallRoot = (Join-Path $env:ProgramData 'OwlAgents'))
$ErrorActionPreference = 'Stop'
if (-not $Repository) {
    $configured = Join-Path $PSScriptRoot 'repository.txt'
    $Repository = if (Test-Path -LiteralPath $configured -PathType Leaf) {
        [IO.File]::ReadAllText($configured).Trim()
    } else { Join-Path $PSScriptRoot '../..' }
}
$project = Join-Path $Repository 'API/OwlAgents.Api/OwlAgents.Api.csproj'
$deploy = Join-Path $InstallRoot 'app'
$logDir = Join-Path $InstallRoot 'logs'
$null = New-Item -ItemType Directory -Force -Path $logDir
$log = Join-Path $logDir ("autostart-{0:yyyyMMdd-HHmmssfff}.log" -f (Get-Date))
function Log([string]$message) { Add-Content -LiteralPath $log -Value $message }
Log "Starting OwlAgents: project=$project deploy=$deploy"
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { Log "Missing project: $project"; exit 2 }
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
& $dotnet publish $project -c Release -o $deploy --nologo *>> $log
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$exe = Join-Path $deploy 'OwlAgents.Api.exe'
& $exe --urls 'http://127.0.0.1:5081' --contentRoot $deploy *>> $log
exit $LASTEXITCODE
