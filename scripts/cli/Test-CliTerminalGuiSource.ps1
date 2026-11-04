#Requires -Version 7.4
[CmdletBinding()]
param(
    [string]$SourceDirectory = (Join-Path $PSScriptRoot '../../src/Automaton.Cli.TerminalGui'),
    [string]$ArchivePath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($SourceDirectory)
$prefix = [IO.Path]::TrimEndingDirectorySeparator($root) + [IO.Path]::DirectorySeparatorChar
$metadata = Get-Content -LiteralPath (Join-Path $root 'source-provenance.json') -Raw | ConvertFrom-Json -AsHashtable
if ($metadata.commit -ne '79e2d14b68f07ed38c8f1f71aca1af7ab16d8d39' -or
    $metadata.archiveSha256 -ne 'C4171146BF71B9740B7E78300338C3DDFD4B74CB0DAFD6F3A8D6CDBDE912073B' -or
    $metadata.license -ne 'MIT' -or $metadata.backportVersion -ne '1.19.0-automaton.2') { throw 'CLI terminal source provenance changed; review the snapshot explicitly.' }
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
function Resolve-SourceFile([string]$relative) {
    if ([IO.Path]::IsPathRooted($relative) -or $relative.Contains('\')) { throw 'Invalid terminal source path.' }
    $path = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Terminal source path escapes its root.' }
    if ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Terminal source links are not accepted.' }
    return $path
}
$expectedPatched = @('ConsoleDrivers/NetDriver.cs','Core/Clipboard/Clipboard.cs')
if (@($metadata.patchedSourceFiles).Count -ne 2 -or
    ((@($metadata.patchedSourceFiles | ForEach-Object { $_.path } | Sort-Object) -join '|') -cne ($expectedPatched -join '|')) -or
    ((@($metadata.modifiedSourceFiles | Sort-Object) -join '|') -cne ($expectedPatched -join '|'))) { throw 'Unexpected terminal source patch scope.' }
$patched = @{}
foreach ($entry in $metadata.patchedSourceFiles) {
    if ($entry.sha256 -notmatch '^[A-F0-9]{64}$' -or $patched.ContainsKey($entry.path)) { throw 'Invalid terminal patch digest or duplicate path.' }
    $patched[$entry.path] = $entry.sha256
}
foreach ($entry in $metadata.upstreamFiles) {
    if (-not $paths.Add($entry.path)) { throw 'Duplicate terminal source path.' }
    $expected = if ($patched.ContainsKey($entry.path)) { $patched[$entry.path] } else { $entry.sha256 }
    if ((Get-FileHash -LiteralPath (Resolve-SourceFile $entry.path)).Hash -ne $expected) { throw "Terminal source hash mismatch: $($entry.path)" }
}
foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -Filter '*.cs' -File) {
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')
    if ($relative -match '^(obj|bin)/') { continue }
    if (-not $paths.Contains($relative)) { throw "Untracked terminal source file: $relative" }
}
if ((Get-FileHash -LiteralPath (Resolve-SourceFile 'backport.patch')).Hash -ne $metadata.patchSha256) { throw 'Terminal backport patch hash changed.' }
foreach ($name in @('Automaton.Cli.TerminalGui.csproj','packages.lock.json','source-provenance.json','BACKPORT.md','backport.patch','.gitattributes')) {
    $null = Resolve-SourceFile $name
    $null = $paths.Add($name)
}
$result = [ordered]@{ id='Terminal.Gui'; version=$metadata.backportVersion; license='MIT'; upstreamCommit=$metadata.commit; upstreamArchiveSha256=$metadata.archiveSha256; patchSha256=$metadata.patchSha256; files=$paths.Count }
if ($ArchivePath) {
    $archive = [IO.Path]::GetFullPath($ArchivePath)
    if (Test-Path -LiteralPath $archive) { throw 'Source archive already exists.' }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($archive)) | Out-Null
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $paths | Sort-Object) {
            $entry = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(1980,1,1,0,0,0,[TimeSpan]::Zero)
            $input = [IO.File]::OpenRead((Resolve-SourceFile $name))
            $output = $entry.Open()
            try { $input.CopyTo($output) } finally { $output.Dispose(); $input.Dispose() }
        }
    } finally { $zip.Dispose() }
    $result['archiveSha256'] = (Get-FileHash -LiteralPath $archive).Hash
}
[pscustomobject]$result
