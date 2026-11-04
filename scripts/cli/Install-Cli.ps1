#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Install','Rollback','Repair','Uninstall')][string]$Action = 'Install',
    [Parameter(Mandatory)][string]$InstallDirectory,
    [string]$PackageDirectory,
    [ValidatePattern('^[0-9A-Za-z.-]+$')][string]$Version
)
. (Join-Path $PSScriptRoot 'Common.ps1')
$root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($InstallDirectory))
if ($root -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetPathRoot($root)) -or $root -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([Environment]::GetFolderPath('UserProfile')))) { throw 'Choose a dedicated CLI installation directory.' }
# Serialize mutations before reading the receipt, including first installation.
# A named mutex survives no files and is released by the OS after a killed owner.
$lockIdentity = if ($IsWindows) { $root.ToUpperInvariant() } else { $root }
$lockHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($lockIdentity)))
$installMutex = [Threading.Mutex]::new($false, ('Automaton.Cli.Install.' + $lockHash))
$ownsMutex = $false
try {
    try { $ownsMutex = $installMutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $ownsMutex = $true }
    if (-not $ownsMutex) { throw 'Another installer is changing this CLI installation. Retry after it finishes.' }
    for ($ancestor = $root; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
        if ((Test-Path -LiteralPath $ancestor) -and ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Installation paths must not traverse reparse points.' }
    }
$marker = Join-Path $root '.automaton-cli-install.json'
$receipt = $null
$recoveredReceiptFiles = @()
if (Test-Path -LiteralPath $root) {
    if (-not (Test-Path -LiteralPath $marker)) { throw 'Existing directory is not a managed CLI installation.' }
    $receipt = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json -AsHashtable
    if ($receipt.schemaVersion -ne 1 -or $receipt.root -ne $root) { throw 'Installation receipt does not match this directory.' }
    if ($receipt.versions -isnot [hashtable] -or $receipt.active -isnot [string] -or ($receipt.active -ne '' -and -not $receipt.versions.ContainsKey($receipt.active))) { throw 'Invalid installation receipt version table.' }
    foreach ($installedKey in $receipt.versions.Keys) {
        if ($installedKey -notmatch '^[0-9A-Za-z.-]+$' -or $installedKey -in @('.','..') -or $receipt.versions[$installedKey] -notmatch '^[0-9A-Fa-f]{64}$') { throw 'Invalid installed version/hash in receipt.' }
    }
    foreach ($entry in Get-ChildItem -LiteralPath $root -Force -Recurse) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Installation contains reparse entries; mutation refused.' }
    }
}
if ($Action -eq 'Uninstall') {
    if ($null -eq $receipt) { throw 'No managed installation exists.' }
    $known = @('versions','.automaton-cli-install.json','automaton.ps1','automaton.cmd','automaton')
    foreach ($entry in Get-ChildItem -LiteralPath $root -Force) { if ($entry.Name -notin $known) { throw 'Installation contains unrecognized data; uninstall refused to preserve it.' } }
    foreach ($entry in @(Get-ChildItem -LiteralPath (Join-Path $root 'versions') -Force -ErrorAction SilentlyContinue)) {
        if (-not $receipt.versions.ContainsKey($entry.Name) -or -not $entry.PSIsContainer) { throw 'Unrecognized version/data; uninstall refused.' }
        if ((Get-FileHash -LiteralPath (Join-Path $entry.FullName 'cli-package.json')).Hash -ne $receipt.versions[$entry.Name]) { throw 'Version manifest changed; uninstall refused.' }
        $null = Get-CliPackageManifest $entry.FullName
    }
    # This root was explicitly selected and matches its managed receipt. The CLI
    # profile is stored separately and is never removed by this installer.
    Remove-CliOwnedDirectory $root ([IO.Path]::GetDirectoryName($root))
    Write-Output 'CLI binaries removed. Profile/history were preserved.'
    return
}
if ($Action -eq 'Install') {
    if ([string]::IsNullOrWhiteSpace($PackageDirectory)) { throw '-PackageDirectory is required for Install.' }
    $source = [IO.Path]::GetFullPath($PackageDirectory)
    $manifest = Get-CliPackageManifest $source
    $expectedRuntime = if ($IsWindows) { 'win-x64' } elseif ($IsLinux) { 'linux-x64' } else { throw 'This package installer supports Windows/Linux x64.' }
    if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [Runtime.InteropServices.Architecture]::X64 -or $manifest.runtime -ne $expectedRuntime) { throw 'Package runtime does not match this OS/architecture.' }
    $key = $manifest.version + '-' + $manifest.runtime
    if ($key -notmatch '^[0-9A-Za-z.-]+$') { throw 'Invalid package version/runtime key.' }
    if ($source.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or $root.StartsWith($source + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or $source -eq $root) { throw 'Package and installation roots must be separate.' }
    $destination = Join-Path $root ('versions/' + $key)
    if (Test-Path -LiteralPath $destination) { throw 'This version already exists. Use Rollback to activate it or choose a new version.' }
    $stage = Join-Path $root ('.stage-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($root) | Out-Null
    if ($null -eq $receipt) {
        $receipt = @{ schemaVersion=1; root=$root; active=''; versions=@{} }
        $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $marker -Encoding utf8
    }
    try {
        [IO.Directory]::CreateDirectory($stage) | Out-Null
        Get-ChildItem -LiteralPath $source -Force | Copy-Item -Destination $stage -Recurse
        $null = Get-CliPackageManifest $stage
        if (-not $IsWindows) {
            foreach ($hostName in @('automaton','Automaton.Cli')) { [IO.File]::SetUnixFileMode((Join-Path $stage $hostName), [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute -bor [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::GroupExecute -bor [IO.UnixFileMode]::OtherRead -bor [IO.UnixFileMode]::OtherExecute) }
        }
        [IO.Directory]::CreateDirectory((Join-Path $root 'versions')) | Out-Null
        Move-Item -LiteralPath $stage -Destination $destination
        $receipt.versions[$key] = (Get-FileHash -LiteralPath (Join-Path $destination 'cli-package.json')).Hash
        $receipt.active = $key
    }
    finally { Remove-CliOwnedDirectory $stage $root }
}
elseif ($Action -eq 'Rollback') {
    if ($null -eq $receipt -or [string]::IsNullOrWhiteSpace($Version) -or -not $receipt.versions.ContainsKey($Version)) { throw 'Rollback requires an installed version/runtime key from the receipt.' }
    $destination = Join-Path $root ('versions/' + $Version)
    if ((Get-FileHash -LiteralPath (Join-Path $destination 'cli-package.json')).Hash -ne $receipt.versions[$Version]) { throw 'Installed manifest changed; rollback refused.' }
    $manifest = Get-CliPackageManifest $destination
    $receipt.active = $Version
}
else {
    if ($null -eq $receipt) { throw 'Repair requires a managed installation receipt.' }
    $expectedRuntime = if ($IsWindows) { 'win-x64' } elseif ($IsLinux) { 'linux-x64' } else { throw 'This package installer supports Windows/Linux x64.' }
    if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [Runtime.InteropServices.Architecture]::X64) { throw 'Repair requires a supported x64 host.' }
    # Validate everything before moving/registering anything. Incomplete copies
    # and foreign files remain untouched for human inspection.
    $repairs = @()
    foreach ($entry in Get-ChildItem -LiteralPath $root -Force) {
        if ($entry.Name -in @('versions','.automaton-cli-install.json','automaton.ps1','automaton.cmd','automaton')) { continue }
        if (-not $entry.PSIsContainer -and $entry.Name -match '^\.receipt-[0-9a-f]{32}\.json$') {
            $candidateReceipt = Get-Content -LiteralPath $entry.FullName -Raw | ConvertFrom-Json -AsHashtable
            if ($candidateReceipt.schemaVersion -ne 1 -or $candidateReceipt.root -ne $root -or $candidateReceipt.versions -isnot [hashtable] -or $candidateReceipt.active -isnot [string] -or -not $candidateReceipt.versions.ContainsKey($candidateReceipt.active)) { throw 'Incomplete/invalid receipt candidate; repair refused to preserve it.' }
            $recoveredReceiptFiles += @{ path=$entry.FullName; receipt=$candidateReceipt }
            continue
        }
        if (-not $entry.PSIsContainer -or $entry.Name -notmatch '^\.stage-[0-9a-f]{32}$') { throw 'Unrecognized installation data; repair refused to preserve it.' }
        $stageManifest = Get-CliPackageManifest $entry.FullName
        if ($stageManifest.runtime -ne $expectedRuntime) { throw 'Staged package does not match this OS/architecture.' }
        $stageKey = $stageManifest.version + '-' + $stageManifest.runtime
        $repairs += @{ source=$entry.FullName; key=$stageKey; hash=(Get-FileHash -LiteralPath (Join-Path $entry.FullName 'cli-package.json')).Hash; stage=$true }
    }
    $versionsRoot = Join-Path $root 'versions'
    foreach ($entry in @(Get-ChildItem -LiteralPath $versionsRoot -Force -ErrorAction SilentlyContinue)) {
        if (-not $entry.PSIsContainer) { throw 'Unrecognized data in versions directory; repair refused.' }
        $versionManifest = Get-CliPackageManifest $entry.FullName
        if ($versionManifest.runtime -ne $expectedRuntime) { throw 'Installed package does not match this OS/architecture.' }
        if ($entry.Name -ne ($versionManifest.version + '-' + $versionManifest.runtime)) { throw 'Version directory does not match its manifest.' }
        $hash = (Get-FileHash -LiteralPath (Join-Path $entry.FullName 'cli-package.json')).Hash
        if ($receipt.versions.ContainsKey($entry.Name) -and $receipt.versions[$entry.Name] -ne $hash) { throw 'Registered version manifest changed; repair refused.' }
        $repairs += @{ source=$entry.FullName; key=$entry.Name; hash=$hash; stage=$false }
    }
    $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($repair in $repairs) { if (-not $keys.Add($repair.key)) { throw 'Duplicate version candidates; repair refused to choose or delete one.' } }
    foreach ($registeredKey in $receipt.versions.Keys) { if (-not $keys.Contains($registeredKey)) { throw 'Registered version is missing; repair refused.' } }
    foreach ($candidate in $recoveredReceiptFiles) {
        foreach ($candidateKey in $candidate.receipt.versions.Keys) {
            $matching = @($repairs | Where-Object { $_.key -eq $candidateKey -and $_.hash -eq $candidate.receipt.versions[$candidateKey] })
            if ($matching.Count -ne 1) { throw 'Receipt candidate does not match validated binaries; repair refused.' }
        }
    }
    $selected = if ($Version) { $Version } else { $receipt.active }
    if (-not $selected -or -not $keys.Contains($selected)) { throw 'Repair needs -Version with a validated version/runtime key when no active version is available.' }
    foreach ($repair in $repairs) {
        $recoveredDestination = $repair.source
        if ($repair.stage) {
            [IO.Directory]::CreateDirectory($versionsRoot) | Out-Null
            $recoveredDestination = Join-Path $versionsRoot $repair.key
            Move-Item -LiteralPath $repair.source -Destination $recoveredDestination
        }
        if (-not $IsWindows) {
            foreach ($hostName in @('automaton','Automaton.Cli')) { [IO.File]::SetUnixFileMode((Join-Path $recoveredDestination $hostName), [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute -bor [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::GroupExecute -bor [IO.UnixFileMode]::OtherRead -bor [IO.UnixFileMode]::OtherExecute) }
        }
        $receipt.versions[$repair.key] = $repair.hash
    }
    $receipt.active = $selected
}
# Restore managed launchers before committing activation, including an interrupted
# first install whose launcher file exists but was only partially written.
$launcher = Join-Path $root 'automaton.ps1'
@'
#Requires -Version 7.4
$receipt = Get-Content -LiteralPath (Join-Path $PSScriptRoot '.automaton-cli-install.json') -Raw | ConvertFrom-Json
if ($receipt.root -ne $PSScriptRoot -or $receipt.active -notmatch '^[0-9A-Za-z.-]+$') { throw 'Invalid CLI installation receipt.' }
$versionRoot = Join-Path $PSScriptRoot ('versions/' + $receipt.active)
$manifest = Get-Content -LiteralPath (Join-Path $versionRoot 'cli-package.json') -Raw | ConvertFrom-Json
$entryPoint = if ($IsWindows) { 'automaton.exe' } else { 'automaton' }
if ($manifest.entryPoint -ne $entryPoint) { throw 'Invalid CLI apphost.' }
& (Join-Path $versionRoot $entryPoint) @args
exit $LASTEXITCODE
'@ | Set-Content -LiteralPath $launcher -Encoding utf8
if ($IsWindows) {
    @'
@echo off
pwsh -NoLogo -NoProfile -File "%~dp0automaton.ps1" %*
exit /b %errorlevel%
'@ | Set-Content -LiteralPath (Join-Path $root 'automaton.cmd') -Encoding ascii
}
else {
    @'
#!/usr/bin/env sh
exec pwsh -NoLogo -NoProfile -File "$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)/automaton.ps1" "$@"
'@ | Set-Content -LiteralPath (Join-Path $root 'automaton') -Encoding utf8NoBOM
    [IO.File]::SetUnixFileMode((Join-Path $root 'automaton'), [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute -bor [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::GroupExecute -bor [IO.UnixFileMode]::OtherRead -bor [IO.UnixFileMode]::OtherExecute)
}
# The active pointer is one replace operation, after launchers are available.
# Install/rollback do not mutate running version folders, CLI profiles, PATH,
# connections or settings.
$receiptTemp = Join-Path $root ('.receipt-' + [guid]::NewGuid().ToString('N') + '.json')
$receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $receiptTemp -Encoding utf8
[IO.File]::Move($receiptTemp,$marker,$true)
# Dot-prefixed receipts are hidden on Unix; remove only these prevalidated files.
foreach ($candidate in $recoveredReceiptFiles) { Remove-Item -LiteralPath $candidate.path -Force }
Write-Output ("Installed/activated: " + $receipt.active + ". Launch with pwsh -File `"$launcher`".")
}
finally {
    if ($ownsMutex) { $installMutex.ReleaseMutex() }
    $installMutex.Dispose()
}
