[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $OutputPath
)

$ErrorActionPreference = 'Stop'

function Get-OwlAgentsBuildIdentity([string] $Root) {
    $commit = & git -C $Root rev-parse --short=12 HEAD
    if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{12,40}$') {
        throw 'Cannot determine the source commit; publish was not performed.'
    }
    $status = & git -C $Root status --porcelain --untracked-files=normal
    if ($LASTEXITCODE -ne 0) { throw 'Cannot determine the worktree state; publish was not performed.' }
    return [pscustomobject]@{ commit = $commit.Trim(); dirty = [bool]$status }
}

function Get-OwlAgentsPublicationManifest($Identity, [string] $Version) {
    return [ordered]@{
        version = $Version
        commit = $Identity.commit
        dirty = [bool]$Identity.dirty
        publishedAt = [DateTime]::UtcNow.ToString('O')
    }
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $projectRoot
$solution = Join-Path $projectRoot 'OwlAgentsMcp.slnx'
$serverProject = Join-Path $projectRoot 'OwlAgents.Mcp\OwlAgents.Mcp.csproj'
$cliProject = Join-Path $repoRoot 'CLI\OwlAgents.Cli\OwlAgents.Cli.csproj'
$identity = Get-OwlAgentsBuildIdentity $repoRoot
$dirtyValue = $identity.dirty.ToString().ToLowerInvariant()
$revisionProperty = "-p:SourceRevisionId=$($identity.commit)"
$dirtyProperty = "-p:OwlAgentsBuildDirty=$dirtyValue"
$isDefaultOutput = [string]::IsNullOrWhiteSpace($OutputPath)
if ($isDefaultOutput) {
    $dirtySuffix = if ($identity.dirty) { '-dirty' } else { '' }
    $releaseId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff') + "-$($identity.commit)$dirtySuffix"
    $OutputPath = Join-Path $projectRoot "artifacts\releases\$releaseId"
}
$OutputPath = [IO.Path]::GetFullPath($OutputPath)

& dotnet test $solution -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw 'Tests failed; publish was not performed.' }

# El servidor MCP y el CLI se publican por separado: comparten OwlAgents.Core pero cada uno tiene su
# runtimeconfig y su deps.json, y mezclarlos en la misma carpeta deja al segundo pisando al primero.
$serverOutput = Join-Path $OutputPath 'mcp'
$cliOutput = Join-Path $OutputPath 'cli'

# Query the same evaluated build target/properties used for the binary; do not infer a version
# from the current timestamp or run the published MCP to obtain it.
$version = & dotnet msbuild $serverProject -nologo -t:GetAssemblyVersion -getProperty:InformationalVersion "-p:Configuration=$Configuration" $revisionProperty $dirtyProperty
if ($LASTEXITCODE -ne 0 -or $version -is [array] -or [string]::IsNullOrWhiteSpace($version)) {
    throw 'Cannot determine the host version; publish was not performed.'
}
$version = $version.Trim()

& dotnet publish $serverProject -c $Configuration --nologo --self-contained false -o $serverOutput $revisionProperty $dirtyProperty
if ($LASTEXITCODE -ne 0) { throw 'OwlAgents MCP publish failed.' }

& dotnet publish $cliProject -c $Configuration --nologo --self-contained false -o $cliOutput
if ($LASTEXITCODE -ne 0) { throw 'owl CLI publish failed.' }

$after = Get-OwlAgentsBuildIdentity $repoRoot
if ($after.commit -ne $identity.commit -or $after.dirty -ne $identity.dirty) {
    throw 'Source identity changed during publish; outputs were not activated.'
}
$manifest = Get-OwlAgentsPublicationManifest $identity $version | ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $serverOutput 'version.json'), $manifest + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))

$dll = Join-Path $serverOutput 'OwlAgents.Mcp.dll'
$exe = Join-Path $cliOutput 'owlagents.exe'
if ($isDefaultOutput) {
    # Los clientes apuntan siempre a artifacts\current. Este repo mantiene su junction y sus
    # punteros sin depender del catalogo global del antiguo monorepo.
    $artifacts = Join-Path $projectRoot 'artifacts'
    $current = Join-Path $artifacts 'current'
    if (Test-Path -LiteralPath $current) {
        $item = Get-Item -LiteralPath $current -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            throw "La ruta estable existe pero no es una junction: $current"
        }
        [IO.Directory]::Delete($current)
    }
    New-Item -ItemType Junction -Path $current -Target $OutputPath | Out-Null

    $dll = Join-Path $current 'mcp\OwlAgents.Mcp.dll'
    $exe = Join-Path $current 'cli\owlagents.exe'
    $encoding = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText((Join-Path $artifacts 'current.txt'), $dll, $encoding)
    [IO.File]::WriteAllText((Join-Path $artifacts 'current-cli.txt'), $exe, $encoding)
}
Write-Output $dll
Write-Output $exe
