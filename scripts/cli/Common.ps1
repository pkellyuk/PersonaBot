#Requires -Version 7.4
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-CliNative {
    param([string]$File, [string[]]$Arguments, [string]$Directory = (Get-Location).Path,
        [hashtable]$Environment = @{}, [int]$TimeoutSeconds = 300, [int[]]$ExpectedExit = @(0))
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    foreach ($entry in $Environment.GetEnumerator()) { $start.Environment[$entry.Key] = [string]$entry.Value }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill($true); $process.WaitForExit(); throw "Timed out running $File after $TimeoutSeconds seconds."
        }
        $result = [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output.GetAwaiter().GetResult(); Error = $errorOutput.GetAwaiter().GetResult() }
        if ($result.ExitCode -notin $ExpectedExit) { throw "$File failed ($($result.ExitCode)).`n$($result.Output)`n$($result.Error)" }
        return $result
    }
    finally { $process.Dispose() }
}

# Automaton has no version numbers. A build is its short commit plus that commit's
# date ("a8df8d3-2026-11-05"), the same string Directory.Build.targets stamps into
# every assembly, so a package name and the binary's --version agree.
function Get-AutomatonBuildId {
    param([Parameter(Mandatory)][string]$Repository)
    $head = (Invoke-CliNative git @('show','-s','--format=%H %cs','HEAD') $Repository).Output.Trim()
    if ($head -notmatch '^([0-9a-f]{40}) ([0-9]{4}-[0-9]{2}-[0-9]{2})$') { throw "git did not report HEAD as '<sha> <date>': $head" }
    return $Matches[1].Substring(0, 7) + '-' + $Matches[2]
}

function Remove-CliOwnedDirectory {
    param([string]$Path, [string]$Parent)
    $absolute = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Parent)) + [IO.Path]::DirectorySeparatorChar
    if (-not $absolute.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -or $absolute -eq $root.TrimEnd([IO.Path]::DirectorySeparatorChar)) {
        throw "Refusing cleanup outside the owned parent: $absolute"
    }
    if (Test-Path -LiteralPath $absolute) { Remove-Item -LiteralPath $absolute -Recurse -Force }
}

function Get-CliPackageManifest {
    param([string]$Directory)
    $root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Directory))
    $manifest = Get-Content -LiteralPath (Join-Path $root 'cli-package.json') -Raw | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 1 -or $manifest.product -ne 'Automaton.Cli' -or $manifest.runtime -notin @('win-x64','linux-x64')) { throw 'Unsupported CLI package manifest.' }
    $expectedEntry = if ($manifest.runtime -eq 'win-x64') { 'automaton.exe' } else { 'automaton' }
    if ($manifest.entryPoint -ne $expectedEntry -or $manifest.version -notmatch '^[0-9A-Za-z.-]+$') { throw 'Invalid package entry point/version.' }
    $prefix = [IO.Path]::TrimEndingDirectorySeparator($root) + [IO.Path]::DirectorySeparatorChar
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($asset in $manifest.assets) {
        if ([IO.Path]::IsPathRooted($asset.path) -or $asset.path.Contains('\') -or -not $seen.Add($asset.path)) { throw 'Invalid or duplicate package path.' }
        $file = [IO.Path]::GetFullPath((Join-Path $root $asset.path))
        if (-not $file.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Package path escapes its root.' }
        for ($current = $file; $current -ne $root; $current = [IO.Path]::GetDirectoryName($current)) {
            $item = Get-Item -LiteralPath $current
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Package reparse paths are not allowed.' }
        }
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $asset.sha256 -or (Get-Item -LiteralPath $file).Length -ne $asset.bytes) { throw "Package asset integrity failed: $($asset.path)" }
    }
    $files = @(Get-ChildItem -LiteralPath $root -Recurse -File -Force)
    if (-not $seen.Contains($expectedEntry)) { throw 'Apphost is not in the package inventory.' }
    if (@(Get-ChildItem -LiteralPath $root -Recurse -Force | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -gt 0) { throw 'Package contains reparse entries.' }
    if ($files.Count -ne $seen.Count + 1) { throw 'Package contains unlisted files.' }
    return $manifest
}
