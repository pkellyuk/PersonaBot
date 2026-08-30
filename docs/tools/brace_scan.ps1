param([string]$Path, [int]$StartLine = 1)
$lines = Get-Content -LiteralPath $Path
$depth = 0
$inBlockComment = $false
for ($i = $StartLine - 1; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    $j = 0
    $len = $line.Length
    $inStr = $null   # null, '"', '@', "'"
    while ($j -lt $len) {
        $c = $line[$j]
        $n = if ($j + 1 -lt $len) { $line[$j + 1] } else { [char]0 }
        if ($inBlockComment) {
            if ($c -eq '*' -and $n -eq '/') { $inBlockComment = $false; $j += 2; continue }
            $j++; continue
        }
        switch ($inStr) {
            { $null -eq $_ } {
                if ($c -eq '/' -and $n -eq '/') { break }
                if ($c -eq '/' -and $n -eq '*') { $inBlockComment = $true; $j += 2; continue }
                if ($c -eq '@' -and $n -eq '"') { $inStr = '@'; $j += 2; continue }
                if ($c -eq '"') { $inStr = '"'; $j++; continue }
                if ($c -eq "'") { $inStr = "'"; $j++; continue }
                if ($c -eq '{') { $depth++ }
                if ($c -eq '}') { $depth-- }
                $j++
            }
            '"' {
                if ($c -eq '`') { $j += 2; continue }
                if ($c -eq '"') { $inStr = $null }
                $j++
            }
            '@' {
                if ($c -eq '"' -and $n -eq '"') { $j += 2; continue }
                if ($c -eq '"' -and $n -ne '"') { $inStr = $null }
                $j++
            }
            "'" {
                if ($c -eq '`') { $j += 2; continue }
                if ($c -eq "'") { $inStr = $null }
                $j++
            }
        }
    }
    if ($i -ge 119 -and $i -lt 4616) {
        # report transitions between depth 1 and 2
    }
}
# Re-scan just to report depth-1<->2 transitions
$depth = 0
$inBlockComment = $false
$prev = 0
for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i]
    $j = 0
    $len = $line.Length
    $inStr = $null
    $startDepth = $depth
    while ($j -lt $len) {
        $c = $line[$j]
        $n = if ($j + 1 -lt $len) { $line[$j + 1] } else { [char]0 }
        if ($inBlockComment) {
            if ($c -eq '*' -and $n -eq '/') { $inBlockComment = $false; $j += 2; continue }
            $j++; continue
        }
        switch ($inStr) {
            { $null -eq $_ } {
                if ($c -eq '/' -and $n -eq '/') { break }
                if ($c -eq '/' -and $n -eq '*') { $inBlockComment = $true; $j += 2; continue }
                if ($c -eq '@' -and $n -eq '"') { $inStr = '@'; $j += 2; continue }
                if ($c -eq '$' -and $n -eq '@' -and $j + 2 -lt $len -and $line[$j+2] -eq '"') { $inStr = '@'; $j += 3; continue }
                if ($c -eq '$' -and $n -eq '"') { $inStr = '"'; $j += 2; continue }
                if ($c -eq '"') { $inStr = '"'; $j++; continue }
                if ($c -eq "'") { $inStr = "'"; $j++; continue }
                if ($c -eq '{') { $depth++ }
                if ($c -eq '}') { $depth-- }
                $j++
            }
            '"' {
                if ($c -eq '`') { $j += 2; continue }
                if ($c -eq '"') { $inStr = $null }
                $j++
            }
            '@' {
                if ($c -eq '"' -and $n -eq '"') { $j += 2; continue }
                if ($c -eq '"' -and $n -ne '"') { $inStr = $null }
                $j++
            }
            "'" {
                if ($c -eq '`') { $j += 2; continue }
                if ($c -eq "'") { $inStr = $null }
                $j++
            }
        }
    }
    if ($startDepth -eq 1 -and $depth -eq 2) { '{0,6}: ENTER depth2  {1}' -f ($i+1), $line.Trim() }
    if ($startDepth -eq 2 -and $depth -eq 1) { '{0,6}: EXIT  depth1  {1}' -f ($i+1), $line.Trim() }
}
