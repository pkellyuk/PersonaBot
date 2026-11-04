#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultsDirectory)
. (Join-Path $PSScriptRoot 'Common.ps1')
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('automaton-cli-install-recovery-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($sandbox) | Out-Null
$checks = [Collections.Generic.List[string]]::new()
$installer = Join-Path $PSScriptRoot 'Install-Cli.ps1'
$runtime = if ($IsWindows) { 'win-x64' } else { 'linux-x64' }
$apphost = if ($IsWindows) { 'automaton.exe' } else { 'automaton' }
function New-Fixture([string]$Version) {
    $folder = Join-Path $sandbox ('package-' + $Version)
    [IO.Directory]::CreateDirectory($folder) | Out-Null
    # Integrity fixtures are deliberately not executable; no product/provider is launched.
    [IO.File]::WriteAllText((Join-Path $folder $apphost), 'canned fixture ' + $Version)
    [IO.File]::WriteAllText((Join-Path $folder 'Automaton.Cli'), 'original host fixture')
    $assets = @(Get-ChildItem -LiteralPath $folder -File | ForEach-Object { @{ path=$_.Name; bytes=$_.Length; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash } })
    @{ schemaVersion=1; product='Automaton.Cli'; version=$Version; runtime=$runtime; entryPoint=$apphost; assets=$assets } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $folder 'cli-package.json') -Encoding utf8
    return $folder
}
function Invoke-Installer([string[]]$Arguments, [bool]$Failure=$false) {
    $expected = if ($Failure) { @(1) } else { @(0) }
    return Invoke-CliNative pwsh (@('-NoProfile','-File',$installer) + $Arguments) $sandbox -ExpectedExit $expected -TimeoutSeconds 20
}
function Require([bool]$Condition,[string]$Message) { if (-not $Condition) { throw $Message } }
function Read-Receipt([string]$Root) { return Get-Content -LiteralPath (Join-Path $Root '.automaton-cli-install.json') -Raw | ConvertFrom-Json -AsHashtable }
function Snapshot([string]$Root) {
    return (@(Get-ChildItem -LiteralPath $Root -Recurse -File -Force | Sort-Object FullName | ForEach-Object { $_.FullName.Substring($Root.Length) + ':' + (Get-FileHash -LiteralPath $_.FullName).Hash }) -join "`n")
}
try {
    $first = New-Fixture '1.0.0'; $second = New-Fixture '1.0.1'
    $root = Join-Path $sandbox 'installation with spaces'
    $null = Invoke-Installer @('-InstallDirectory',$root,'-PackageDirectory',$first)
    $key1 = '1.0.0-' + $runtime; $key2 = '1.0.1-' + $runtime
    $marker = Join-Path $root '.automaton-cli-install.json'
    $receiptBefore = [IO.File]::ReadAllBytes($marker)
    # Crash after version move, before committing its receipt.
    Copy-Item -LiteralPath $second -Destination (Join-Path $root ('versions/' + $key2)) -Recurse
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$root)
    $receipt = Read-Receipt $root
    Require ($receipt.active -eq $key1 -and $receipt.versions.ContainsKey($key2)) 'Repair failed to register the completed orphan while preserving the active version.'
    $checks.Add('completed orphan registration preserves active version')
    $null = Invoke-Installer @('-Action','Rollback','-InstallDirectory',$root,'-Version',$key2)
    Require ((Read-Receipt $root).active -eq $key2) 'Recovered version cannot be activated.'
    $checks.Add('recovered version can be explicitly activated')
    $pendingReceipt = Join-Path $root ('.receipt-' + [guid]::NewGuid().ToString('N') + '.json')
    $candidate = Read-Receipt $root; $candidate.active = $key1
    $candidate | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $pendingReceipt
    # Unix treats the dot-prefixed name as hidden. Exercise that attribute on Windows too.
    if ($IsWindows) { [IO.File]::SetAttributes($pendingReceipt, [IO.FileAttributes]::Hidden) }
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$root)
    Require (-not (Test-Path -LiteralPath $pendingReceipt) -and (Read-Receipt $root).active -eq $key2) 'Pending receipt repair activated an uncommitted pointer or retained validated residue.'
    $checks.Add('interrupted receipt commit preserves committed activation')
    [IO.File]::WriteAllText($pendingReceipt,'{"schemaVersion":')
    $before = Snapshot $root
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$root) $true
    Require ((Snapshot $root) -eq $before) 'Partial receipt was deleted or changed.'
    Remove-Item -LiteralPath $pendingReceipt -Force
    $checks.Add('partial receipt preserved')
    # An interrupted first install has a managed receipt but no active pointer.
    $fresh = Join-Path $sandbox 'interrupted first install'; [IO.Directory]::CreateDirectory($fresh) | Out-Null
    @{ schemaVersion=1; root=$fresh; active=''; versions=@{} } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $fresh '.automaton-cli-install.json')
    $stage = Join-Path $fresh ('.stage-' + [guid]::NewGuid().ToString('N')); Copy-Item -LiteralPath $first -Destination $stage -Recurse
    $before = Snapshot $fresh
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$fresh) $true
    Require ((Snapshot $fresh) -eq $before) 'Repair without explicit first version changed data.'
    $checks.Add('first-install recovery requires explicit selection')
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$fresh,'-Version',$key1)
    Require ((Read-Receipt $fresh).active -eq $key1 -and -not (Test-Path -LiteralPath $stage) -and (Test-Path -LiteralPath (Join-Path $fresh 'automaton.ps1'))) 'Completed stage recovery failed.'
    if (-not $IsWindows) {
        foreach ($hostName in @('automaton','Automaton.Cli')) {
            $mode = [IO.File]::GetUnixFileMode((Join-Path $fresh ('versions/' + $key1 + '/' + $hostName)))
            Require (($mode -band [IO.UnixFileMode]::UserExecute) -ne 0) 'Stage recovery did not restore native apphost execution permission.'
        }
    }
    $checks.Add('completed stage recovery and launcher creation')
    $managedLauncher = Join-Path $fresh 'automaton.ps1'
    $launcherHash = (Get-FileHash -LiteralPath $managedLauncher).Hash
    [IO.File]::WriteAllText($managedLauncher,'# interrupted launcher write')
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$fresh)
    Require ((Get-FileHash -LiteralPath $managedLauncher).Hash -eq $launcherHash) 'Repair retained an incomplete launcher.'
    $checks.Add('incomplete managed launcher repair')
    # Validate all candidates before moving any. A partial copy/foreign payload is retained.
    $goodStage = Join-Path $fresh ('.stage-' + [guid]::NewGuid().ToString('N')); Copy-Item -LiteralPath $second -Destination $goodStage -Recurse
    $badStage = Join-Path $fresh ('.stage-' + [guid]::NewGuid().ToString('N')); [IO.Directory]::CreateDirectory($badStage) | Out-Null
    [IO.File]::WriteAllText((Join-Path $badStage 'personal.txt'),'preserve me')
    $before = Snapshot $fresh
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$fresh) $true
    Require ((Snapshot $fresh) -eq $before -and (Test-Path -LiteralPath $goodStage)) 'Partial-stage refusal mutated validated candidates or foreign data.'
    $checks.Add('partial copies preserved and repair is prevalidated')
    Remove-CliOwnedDirectory $badStage $fresh
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$fresh)
    $checks.Add('repair retries after operator removes incomplete fixture')
    # Tampering must not be blessed by rebuilding the receipt.
    $payload = Join-Path $fresh ('versions/' + $key2 + '/' + $apphost)
    [IO.File]::AppendAllText($payload,'tamper'); $before = Snapshot $fresh
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$fresh) $true
    Require ((Snapshot $fresh) -eq $before) 'Repair accepted or rewrote tampered payload.'
    $checks.Add('tampered payload refusal')
    # Cross-process ownership blocks a second mutation before it reads/writes a receipt.
    $identity = if ($IsWindows) { $root.ToUpperInvariant() } else { $root }
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identity)))
    $mutex = [Threading.Mutex]::new($false, ('Automaton.Cli.Install.' + $hash)); $owned = $false
    try {
        $owned = $mutex.WaitOne(0); Require $owned 'Fixture failed to acquire installer mutex.'
        $before = Snapshot $root
        $denied = Invoke-Installer @('-Action','Rollback','-InstallDirectory',$root,'-Version',$key1) $true
        Require ($denied.Error.Contains('Another installer') -and (Snapshot $root) -eq $before) 'Concurrent mutation did not refuse cleanly.'
    } finally { if ($owned) { $mutex.ReleaseMutex() }; $mutex.Dispose() }
    $null = Invoke-Installer @('-Action','Rollback','-InstallDirectory',$root,'-Version',$key1)
    $checks.Add('concurrent mutation refusal and released-lock retry')
    # Exercise OS release of a mutex after abrupt installer-process termination.
    $ownerScript = Join-Path $sandbox 'mutex-owner.ps1'; $readyFile = Join-Path $sandbox 'mutex-ready'
    @'
param([string]$Name,[string]$Ready)
$mutex = [Threading.Mutex]::new($false,$Name)
if (-not $mutex.WaitOne(0)) { exit 2 }
[IO.File]::WriteAllText($Ready,'ready')
[Threading.Thread]::Sleep(30000)
'@ | Set-Content -LiteralPath $ownerScript
    $start = [Diagnostics.ProcessStartInfo]::new('pwsh'); $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    foreach ($argument in @('-NoProfile','-File',$ownerScript,('Automaton.Cli.Install.' + $hash),$readyFile)) { $start.ArgumentList.Add($argument) }
    $owner = [Diagnostics.Process]::Start($start)
    try {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $readyFile)) {
            if ($owner.HasExited -or $watch.Elapsed.TotalSeconds -gt 10) { throw 'Fixture mutex owner failed startup.' }
            Start-Sleep -Milliseconds 25
        }
        $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$root) $true
        $owner.Kill($true); $owner.WaitForExit()
        $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$root)
    } finally { if (-not $owner.HasExited) { $owner.Kill($true); $owner.WaitForExit() }; $owner.Dispose() }
    $checks.Add('killed installer releases mutation ownership')
    # Receipt traversal cannot become a rollback path.
    $receipt = Read-Receipt $root; $receipt.versions['..'] = '0' * 64
    $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $marker
    $before = Snapshot $root
    $null = Invoke-Installer @('-Action','Rollback','-InstallDirectory',$root,'-Version','..') $true
    Require ((Snapshot $root) -eq $before) 'Invalid receipt path changed the installation.'
    [IO.File]::WriteAllBytes($marker,$receiptBefore)
    $checks.Add('invalid receipt path refusal')
    $drive = [IO.Path]::GetPathRoot($sandbox)
    $refusal = Invoke-Installer @('-InstallDirectory',$drive,'-PackageDirectory',$first) $true
    Require ($refusal.Error.Contains('dedicated CLI installation directory')) 'Filesystem-root installation guard failed.'
    $checks.Add('filesystem-root installation refusal')
    $null = Invoke-Installer @('-Action','Repair','-InstallDirectory',$root)
    $null = Invoke-Installer @('-Action','Uninstall','-InstallDirectory',$root)
    Require (-not (Test-Path -LiteralPath $root)) 'Recovered installation cannot be uninstalled.'
    $checks.Add('repaired installation uninstall')
    [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($ResultsDirectory)) | Out-Null
    @{ schemaVersion=1; runtime=$runtime; checks=$checks.ToArray(); realExecutable=$false } | ConvertTo-Json -Depth 5 | Tee-Object -FilePath (Join-Path $ResultsDirectory 'install-recovery.json')
}
finally { Remove-CliOwnedDirectory $sandbox ([IO.Path]::GetTempPath()) }
