#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Archive, [string]$UpgradeArchive, [switch]$RunProcessTests, [switch]$NoBuildProcessTests, [string]$ResultsDirectory)
. (Join-Path $PSScriptRoot 'Common.ps1')
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('automaton-cli-package-test-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($sandbox) | Out-Null
if (-not $ResultsDirectory) { $ResultsDirectory = Join-Path ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Archive))) ([IO.Path]::GetFileNameWithoutExtension($Archive) + '-checks') }
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
[IO.Directory]::CreateDirectory($ResultsDirectory) | Out-Null
$testProfile = Join-Path $sandbox 'profile'
$installation = Join-Path $sandbox 'installation with spaces'
$environment = @{ AUTOMATON_CLI_HOME=$testProfile; DOTNET_ROOT=(Join-Path $sandbox 'missing-dotnet'); DOTNET_MULTILEVEL_LOOKUP='0' }
function Expand-TestPackage([string]$File,[string]$Name) {
    $absolute = [IO.Path]::GetFullPath($File)
    $checksum = (Get-Content -LiteralPath ($absolute + '.sha256') -Raw).Split(' ',[StringSplitOptions]::RemoveEmptyEntries)[0]
    if ((Get-FileHash -LiteralPath $absolute).Hash -ne $checksum) { throw 'Archive checksum mismatch.' }
    $destination = Join-Path $sandbox $Name
    [IO.Compression.ZipFile]::ExtractToDirectory($absolute,$destination)
    $manifest = Get-CliPackageManifest $destination
    return @{ Root=$destination; Manifest=$manifest }
}
try {
    $package = Expand-TestPackage $Archive 'package'
    $installer = Join-Path $package.Root 'Install-Cli.ps1'
    $manifest = $package.Manifest
    if (Test-Path -LiteralPath (Join-Path $package.Root 'sbom.spdx.json')) {
        $null = & (Join-Path $PSScriptRoot 'Test-CliSbom.ps1') -Payload $package.Root -Version $manifest.version -Runtime $manifest.runtime
    }
    foreach ($guide in @('CLI-USAGE.md','cli-packaging.md','cli-production-plan.md','cli-release-acceptance.md','cli-redesign.md','cli-soak.md','cli-completion-audit.md')) {
        if (-not (Test-Path -LiteralPath (Join-Path $package.Root $guide) -PathType Leaf)) { throw "Packaged operator guide is missing: $guide" }
    }
    if (-not ([IO.File]::ReadAllText((Join-Path $package.Root 'CLI-USAGE.md')).Contains('devices connect DEVICE_ID --check'))) { throw 'Packaged command guide is missing device inspection usage.' }
    $native = Join-Path $package.Root $manifest.entryPoint
    if (-not $IsWindows) {
        foreach ($hostName in @('automaton','Automaton.Cli')) { [IO.File]::SetUnixFileMode((Join-Path $package.Root $hostName), [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute -bor [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::GroupExecute -bor [IO.UnixFileMode]::OtherRead -bor [IO.UnixFileMode]::OtherExecute) }
    }
    $help = Invoke-CliNative $native @('--help') $sandbox -Environment $environment -TimeoutSeconds 20
    if (-not $help.Output.Contains('Automaton CLI') -or (Test-Path -LiteralPath $testProfile)) { throw 'Packaged help failed or touched the profile.' }
    $version = Invoke-CliNative $native @('--version') $sandbox -Environment $environment -TimeoutSeconds 20
    if (-not $version.Output.Contains($manifest.version)) { throw 'Published version does not match its manifest.' }
    $doctor = Invoke-CliNative $native @('doctor','--format','json') $sandbox -Environment $environment -ExpectedExit @(5) -TimeoutSeconds 20
    if (($doctor.Output | ConvertFrom-Json).exitCode -ne 5 -or (Test-Path -LiteralPath (Join-Path $testProfile 'configcli.db'))) { throw 'Packaged diagnostics failed or created a database.' }
    $projects = Invoke-CliNative $native @('project','list','--format','json') $sandbox -Environment $environment -TimeoutSeconds 20
    if (($projects.Output | ConvertFrom-Json).exitCode -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $testProfile 'configcli.db'))) { throw 'Native SQLite/profile initialization failed.' }
    $historyBytes = (Get-FileHash -LiteralPath (Join-Path $testProfile 'configcli.db')).Hash
    $null = Invoke-CliNative pwsh @('-NoProfile','-File',$installer,'-InstallDirectory',$installation,'-PackageDirectory',$package.Root) $sandbox
    $launcher = Join-Path $installation 'automaton.ps1'
    $installed = Invoke-CliNative pwsh @('-NoProfile','-File',$launcher,'--version') $sandbox -Environment $environment
    if (-not $installed.Output.Contains($manifest.version)) { throw 'Installed launcher version failed.' }
    if ($UpgradeArchive) {
        $upgrade = Expand-TestPackage $UpgradeArchive 'upgrade'
        $installer = Join-Path $upgrade.Root 'Install-Cli.ps1'
        $null = Invoke-CliNative pwsh @('-NoProfile','-File',$installer,'-InstallDirectory',$installation,'-PackageDirectory',$upgrade.Root) $sandbox
        $updated = Invoke-CliNative pwsh @('-NoProfile','-File',$launcher,'--version') $sandbox -Environment $environment
        if (-not $updated.Output.Contains($upgrade.Manifest.version)) { throw 'Upgrade did not activate its new version.' }
        $oldKey = $manifest.version + '-' + $manifest.runtime
        $null = Invoke-CliNative pwsh @('-NoProfile','-File',$installer,'-Action','Rollback','-InstallDirectory',$installation,'-Version',$oldKey) $sandbox
        $rolledBack = Invoke-CliNative pwsh @('-NoProfile','-File',$launcher,'--version') $sandbox -Environment $environment
        if (-not $rolledBack.Output.Contains($manifest.version)) { throw 'Rollback did not restore the previous version.' }
    }
    # Recover a completed copy whose version was never registered. This also
    # exercises first-install activation recovery against the real native payload.
    $installedMarker = Join-Path $installation '.automaton-cli-install.json'
    $interruptedReceipt = Get-Content -LiteralPath $installedMarker -Raw | ConvertFrom-Json -AsHashtable
    $recoveryKey = $interruptedReceipt.active
    $interruptedReceipt.versions.Remove($recoveryKey); $interruptedReceipt.active = ''
    $interruptedReceipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $installedMarker
    $null = Invoke-CliNative pwsh @('-NoProfile','-File',$installer,'-Action','Repair','-InstallDirectory',$installation,'-Version',$recoveryKey) $sandbox
    $recovered = Invoke-CliNative pwsh @('-NoProfile','-File',$launcher,'--version') $sandbox -Environment $environment
    if (-not $recovered.Output.Contains($manifest.version)) { throw 'Repair failed to reactivate the installed native payload.' }
    # A changed payload must fail integrity validation before installation.
    $tampered = Join-Path $package.Root 'CLI-USAGE.md'; $original = [IO.File]::ReadAllBytes($tampered)
    try {
        [IO.File]::AppendAllText($tampered,'tampered')
        $refused = $false; try { $null = Get-CliPackageManifest $package.Root } catch { $refused = $true }
        if (-not $refused) { throw 'Tampered package was accepted.' }
    }
    finally { [IO.File]::WriteAllBytes($tampered,$original) }
    if ($RunProcessTests) {
        $active = Get-Content -LiteralPath (Join-Path $installation '.automaton-cli-install.json') -Raw | ConvertFrom-Json
        $testExecutable = Join-Path $installation ('versions/' + $active.active + '/' + $manifest.entryPoint)
        $testEnvironment = @{ AUTOMATON_CLI_ACCEPTANCE_EXECUTABLE=$testExecutable; DOTNET_CLI_TELEMETRY_OPTOUT='1' }
        $filter = 'FullyQualifiedName~ProfileProcessTests.Read_only_executable|FullyQualifiedName~ProfileProcessTests.Batch_CSharp|FullyQualifiedName~ProfileProcessTests.Batch_timeout_stops_a_non_cooperative_CSharp|FullyQualifiedName~ProfileProcessTests.Script_questions|FullyQualifiedName~ProfileProcessTests.CSharp_host_calls|FullyQualifiedName~ProfileProcessTests.Review_executable|FullyQualifiedName~ProfileProcessTests.Profile_|FullyQualifiedName~ProfileProcessTests.Recovery_resolution_executable|FullyQualifiedName~ProfileProcessTests.Chat_import_executable|FullyQualifiedName~ProfileProcessTests.Config_executable|FullyQualifiedName~ProfileProcessTests.Models_executable|FullyQualifiedName~ProfileProcessTests.Devices_executable|FullyQualifiedName~ProfileProcessTests.Real_attachment_only_runs|FullyQualifiedName~ProfileProcessTests.MCP_tool_images'
        $testArguments = @('test',(Join-Path $repository 'src/Automaton.Cli.Tests/Automaton.Cli.Tests.csproj'),'-c','Release','--filter',$filter,'--logger','trx;LogFileName=packaged-process.trx','--results-directory',$ResultsDirectory)
        if ($NoBuildProcessTests) { $testArguments += @('--no-build','--no-restore') }
        $result = Invoke-CliNative dotnet $testArguments $repository -Environment $testEnvironment -TimeoutSeconds 180
        Write-Output $result.Output
    }
    # Unexpected data under an installation is preserved instead of recursively removed.
    $foreign = Join-Path $installation 'do-not-delete.txt'; [IO.File]::WriteAllText($foreign,'preserve')
    $blocked = Invoke-CliNative pwsh @('-NoProfile','-File',$installer,'-Action','Uninstall','-InstallDirectory',$installation) $sandbox -ExpectedExit @(1)
    if (-not (Test-Path -LiteralPath $foreign)) { throw 'Uninstall deleted unrecognized data.' }
    Remove-Item -LiteralPath $foreign
    $null = Invoke-CliNative pwsh @('-NoProfile','-File',$installer,'-Action','Uninstall','-InstallDirectory',$installation) $sandbox
    if ((Test-Path -LiteralPath $installation) -or (Get-FileHash -LiteralPath (Join-Path $testProfile 'configcli.db')).Hash -ne $historyBytes) { throw 'Uninstall failed or changed profile/history.' }
    $report = [ordered]@{ schemaVersion=1; runtime=$manifest.runtime; version=$manifest.version; checks=@('checksum','asset integrity','operator guides','help/version','doctor','native SQLite','install','interrupted registration repair','tamper refusal','uninstall data protection','profile preservation'); upgradeRollback=[bool]$UpgradeArchive; processTests=[bool]$RunProcessTests }
    $report | ConvertTo-Json -Depth 5 | Tee-Object -FilePath (Join-Path $ResultsDirectory 'package-smoke.json')
}
finally { Remove-CliOwnedDirectory $sandbox ([IO.Path]::GetTempPath()) }
