# Update individual JSON values without reserializing unrelated configuration.
# Windows PowerShell 5.1 compatible; no external JSON editor required.
function Set-McpJsonValue {
    param([string] $Text, [string[]] $Path, $Value)

    # Validate before applying textual edits. Token offsets preserve whitespace and escapes.
    $null = ConvertFrom-Json -InputObject $Text -ErrorAction Stop
    $tokens = [regex]::Matches($Text, '"(?:\\.|[^"\\])*"|[{}\[\]:,]|true|false|null|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?')
    $cursor = 0
    function Read-JsonNode([ref] $Index) {
        $first = $tokens[$Index.Value]
        $members = [ordered]@{}
        $Index.Value++
        if ($first.Value -eq '{') {
            while ($tokens[$Index.Value].Value -ne '}') {
                $key = ConvertFrom-Json -InputObject $tokens[$Index.Value].Value
                $Index.Value += 2 # key and colon
                if ($members.Contains($key)) { throw "Duplicate JSON property: $key" }
                $members[$key] = Read-JsonNode $Index
                if ($tokens[$Index.Value].Value -eq ',') { $Index.Value++ }
            }
            $Index.Value++
        } elseif ($first.Value -eq '[') {
            while ($tokens[$Index.Value].Value -ne ']') {
                $null = Read-JsonNode $Index
                if ($tokens[$Index.Value].Value -eq ',') { $Index.Value++ }
            }
            $Index.Value++
        }
        $last = $tokens[$Index.Value - 1]
        return [pscustomobject]@{
            Start = $first.Index
            End = $last.Index + $last.Length
            Kind = $first.Value
            Members = $members
        }
    }
    $node = Read-JsonNode ([ref] $cursor)
    for ($level = 0; $level -lt $Path.Count; $level++) {
        if ($node.Kind -ne '{') { throw "Expected JSON object at $($Path[0..$level] -join '.')" }
        $key = $Path[$level]
        if ($node.Members.Contains($key)) {
            $node = $node.Members[$key]
            if ($level -lt $Path.Count - 1) { continue }
            $old = $Text.Substring($node.Start, $node.End - $node.Start)
            $json = ConvertTo-Json -InputObject $Value -Depth 100 -Compress
            $oldValue = (ConvertFrom-Json -InputObject ('{"value":' + $old + '}')).value
            $normalized = ConvertTo-Json -InputObject $oldValue -Depth 100 -Compress
            if ($normalized -ceq $json) { return $Text }
            return $Text.Substring(0, $node.Start) + $json + $Text.Substring($node.End)
        }

        $nested = $Value
        for ($i = $Path.Count - 1; $i -gt $level; $i--) {
            $nested = [ordered]@{ $Path[$i] = $nested }
        }
        $entry = (ConvertTo-Json -InputObject $key -Compress) + ': ' +
            (ConvertTo-Json -InputObject $nested -Depth 100 -Compress)
        $close = $node.End - 1
        $body = $Text.Substring($node.Start + 1, $close - $node.Start - 1)
        $insert = $close - ($body.Length - $body.TrimEnd().Length)
        $separator = if ($node.Members.Count) { ',' } else { '' }
        if ($body -match '\r?\n') {
            $newline = if ($Text.Contains("`r`n")) { "`r`n" } else { "`n" }
            $indentMatch = [regex]::Match($body, '\r?\n([ \t]*)"')
            $indent = if ($indentMatch.Success) { $indentMatch.Groups[1].Value } else {
                [regex]::Match($body, '(?:^|\n)([ \t]*)$').Groups[1].Value + '  '
            }
            $separator += $newline + $indent
        } elseif ($node.Members.Count) { $separator += ' ' }
        return $Text.Substring(0, $insert) + $separator + $entry + $Text.Substring($insert)
    }
}

function Update-McpJson {
    [CmdletBinding(SupportsShouldProcess)]
    param([string] $ConfigPath, [string] $ServerName, [System.Collections.IDictionary] $Properties)

    $exists = Test-Path -LiteralPath $ConfigPath -PathType Leaf
    $original = if ($exists) { [IO.File]::ReadAllText($ConfigPath) } else { "{`n  `"mcpServers`": {}`n}`n" }
    $updated = $original
    foreach ($key in $Properties.Keys) {
        $updated = Set-McpJsonValue -Text $updated -Path @('mcpServers', $ServerName, $key) -Value $Properties[$key]
    }
    $null = ConvertFrom-Json -InputObject $updated -ErrorAction Stop
    if (($updated -cne $original -or -not $exists) -and $PSCmdlet.ShouldProcess($ConfigPath, "Update $ServerName MCP configuration")) {
        $bom = $false
        if ($exists) {
            $bytes = [IO.File]::ReadAllBytes($ConfigPath)
            $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191
        }
        [IO.Directory]::CreateDirectory((Split-Path -Parent $ConfigPath)) | Out-Null
        [IO.File]::WriteAllText($ConfigPath, $updated, [Text.UTF8Encoding]::new($bom))
    }
}
