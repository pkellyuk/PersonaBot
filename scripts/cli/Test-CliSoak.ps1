#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultsDirectory, [ValidateRange(5,86400)][int]$Seconds = 7200)
. (Join-Path $PSScriptRoot 'Common.ps1')
$results = [IO.Path]::GetFullPath($ResultsDirectory)
if (Test-Path -LiteralPath $results) { throw 'Choose a new results directory so earlier soak evidence is preserved.' }
[IO.Directory]::CreateDirectory($results) | Out-Null
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('automaton-cli-soak-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($sandbox) | Out-Null
try {
    $build = Join-Path $sandbox 'build'; $project = Join-Path $PSScriptRoot 'soak/CliSoak.csproj'
    $built = Invoke-CliNative dotnet @('build',$project,'-c','Release','--artifacts-path',$build,'-p:UseSharedCompilation=false') $PSScriptRoot -TimeoutSeconds 240 -ExpectedExit @(0,1)
    $built.Output | Set-Content -LiteralPath (Join-Path $results 'build.log') -Encoding utf8
    if ($built.ExitCode -ne 0) { throw "Soak harness build failed; see $results/build.log." }
    $binary = Join-Path $build 'bin/CliSoak/release/Automaton.Cli.Tests.dll'
    $inventory = @(Get-ChildItem -LiteralPath ([IO.Path]::GetDirectoryName($binary)) -Filter *.dll | Sort-Object Name | ForEach-Object { @{ name=$_.Name; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash } })
    $repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
    $listed = Invoke-CliNative git @('ls-files','--cached','--others','--exclude-standard','--','src/Automaton.Cli','src/Automaton.Cli.TerminalGui','src/Automaton.Core','src/Automaton.AI','src/Automaton.Tools','src/Automaton.Mcp','src/Automaton.Dsp','src/ManagedWget','src/Directory.Build.props') $repository
    $sourceHash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    $sourceCount = 0
    $sourceInventory = [Collections.Generic.List[object]]::new()
    $sourceArchivePath = Join-Path $results 'source-snapshot.zip'
    $sourceArchive = [IO.Compression.ZipFile]::Open($sourceArchivePath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($relative in @($listed.Output -split '\r?\n' | Where-Object { $_ -and ([IO.Path]::GetExtension($_) -in @('.cs','.csproj','.props','.targets','.resx','.snk') -or [IO.Path]::GetFileName($_) -in @('global.json','packages.lock.json','source-provenance.json')) } | Sort-Object -Unique)) {
            $sourceHash.AppendData([Text.Encoding]::UTF8.GetBytes($relative + "`n"))
            $sourceFile = Join-Path $repository $relative
            if ([IO.File]::Exists($sourceFile)) {
                $bytes = [IO.File]::ReadAllBytes($sourceFile)
                $digest = [Security.Cryptography.SHA256]::HashData($bytes)
                $sourceHash.AppendData([byte[]]@(1))
                $sourceHash.AppendData($digest)
                $entry = $sourceArchive.CreateEntry($relative.Replace('\','/'))
                $stream = $entry.Open()
                try { $stream.Write($bytes) } finally { $stream.Dispose() }
                $sourceInventory.Add(@{ path=$relative; exists=$true; sha256=[Convert]::ToHexString($digest) })
            } else {
                $sourceHash.AppendData([byte[]]@(0)) # Tracked deletions are part of the source state.
                $sourceInventory.Add(@{ path=$relative; exists=$false })
            }
            $sourceCount++
        }
        $sourceDigest = [Convert]::ToHexString($sourceHash.GetHashAndReset())
        $harness = Invoke-CliNative git @('ls-files','--cached','--others','--exclude-standard','--','scripts/cli/soak','scripts/cli/fixtures/NativeInputLoopHarness.cs','scripts/cli/Test-CliSoak.ps1','scripts/cli/Common.ps1') $repository
        foreach ($relative in @($harness.Output -split '\r?\n' | Where-Object { $_ } | Sort-Object -Unique)) {
            $sourceFile = Join-Path $repository $relative
            if (-not [IO.File]::Exists($sourceFile)) { continue }
            $bytes = [IO.File]::ReadAllBytes($sourceFile)
            $entry = $sourceArchive.CreateEntry($relative.Replace('\','/')); $stream = $entry.Open()
            try { $stream.Write($bytes) } finally { $stream.Dispose() }
            $sourceInventory.Add(@{ path=$relative; exists=$true; harness=$true; sha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) })
        }
    } finally { $sourceHash.Dispose(); $sourceArchive.Dispose() }
    $sourceInventory | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $results 'source-files.json') -Encoding utf8
    @{ schemaVersion=2; seconds=$Seconds; assemblies=$inventory; runtimeSourceSha256=$sourceDigest; sourceFiles=$sourceCount; sourceSnapshotSha256=(Get-FileHash -LiteralPath $sourceArchivePath).Hash; commit=(Invoke-CliNative git @('rev-parse','HEAD') $repository).Output.Trim(); sdk=(Invoke-CliNative dotnet @('--version') $PSScriptRoot).Output.Trim() } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $results 'soak-build.json') -Encoding utf8
    $run = Invoke-CliNative dotnet @($binary,$results,$sandbox,$Seconds.ToString()) $sandbox -TimeoutSeconds ($Seconds + 300) -ExpectedExit @(-532462766,0,1,130,134,137)
    $run.Output | Set-Content -LiteralPath (Join-Path $results 'stdout.log') -Encoding utf8
    $run.Error | Set-Content -LiteralPath (Join-Path $results 'stderr.log') -Encoding utf8
    if ($run.ExitCode -ne 0) { throw "Soak harness failed ($($run.ExitCode)); see $results/soak-result.json and stderr.log." }
    Get-Content -LiteralPath (Join-Path $results 'soak-result.json') -Raw | Write-Output
}
catch {
    @{ schemaVersion=1; status='runner-failed'; error=$_.Exception.Message } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'soak-runner-error.json') -Encoding utf8
    throw
}
finally { Remove-CliOwnedDirectory $sandbox ([IO.Path]::GetTempPath()) }
@{ schemaVersion=1; status='complete'; completedUtc=[DateTimeOffset]::UtcNow.ToString('O'); sandboxRemoved=$true } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'soak-runner-complete.json') -Encoding utf8
