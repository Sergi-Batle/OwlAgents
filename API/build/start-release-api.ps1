[CmdletBinding()]
param([string]$InstallRoot = (Join-Path $env:ProgramData 'OwlAgents'))
$ErrorActionPreference = 'Stop'
$root = Join-Path $InstallRoot 'app'
$exe = Join-Path $root 'OwlAgents.Api.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing published app: $exe" }
& $exe --urls 'http://127.0.0.1:5081' --contentRoot $root
exit $LASTEXITCODE
