#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('win-x64','linux-x64')][string]$Runtime,
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$')][string]$Version = '0.7.0-cli.preview.1',
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$AllowVulnerablePreview
)
. (Join-Path $PSScriptRoot 'Common.ps1')
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$project = Join-Path $repository 'src/Automaton.Cli'
$output = [IO.Path]::GetFullPath($OutputDirectory)
$stage = Join-Path ([IO.Path]::GetTempPath()) ('automaton-cli-publish-' + [guid]::NewGuid().ToString('N'))
$build = Join-Path $stage 'build'
$payload = Join-Path $stage 'payload'
$environment = @{ DOTNET_CLI_TELEMETRY_OPTOUT='1'; DOTNET_NOLOGO='1'; MSBUILDDISABLENODEREUSE='1'; DOTNET_CLI_USE_MSBUILD_SERVER='0' }
$environment['ArtifactsPath'] = $build
$environment['RuntimeIdentifiers'] = 'win-x64;linux-x64'
$environment['PathMap'] = "$repository=/_/src,$build=/_/build"
$name = "automaton-cli-$Version-$Runtime"
if (Test-Path -LiteralPath (Join-Path $output "$name.zip")) { throw 'Output archive already exists; use a new output directory/version.' }
try {
    $null = & (Join-Path $PSScriptRoot 'Test-CliTerminalGuiSource.ps1')
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    [IO.Directory]::CreateDirectory($output) | Out-Null
    $sdk = (Invoke-CliNative dotnet @('--version') $project -Environment $environment).Output.Trim()
    $pin = Get-Content -LiteralPath (Join-Path $project 'global.json') -Raw | ConvertFrom-Json
    if (($sdk.Split('.')[0..1] -join '.') -ne '10.0') { throw "Unsupported SDK: $sdk" }
    $restore = Invoke-CliNative dotnet @('restore','Automaton.Cli.csproj','--locked-mode','--artifacts-path',$build) $project -Environment $environment
    $restore.Output | Set-Content -LiteralPath (Join-Path $output "$name-restore.log") -Encoding utf8
    $auditResult = Invoke-CliNative dotnet @('list','Automaton.Cli.csproj','package','--vulnerable','--include-transitive','--format','json','--no-restore') $project -Environment $environment
    $audit = $auditResult.Output | ConvertFrom-Json -AsHashtable
    foreach ($auditProject in $audit.projects) { $auditProject.path = [IO.Path]::GetRelativePath($repository,$auditProject.path).Replace('\','/') }
    $audit.sources = @($audit.sources | ForEach-Object { if ($_ -match '^https?://') { $uri = [uri]$_; $uri.Scheme + '://' + $uri.Host } else { '[local-feed]' } })
    $audit | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $output "$name-audit.json") -Encoding utf8
    if ($audit.ContainsKey('logs') -and @($audit.logs | Where-Object { $_.level -in @('error','warning') }).Count -gt 0) { throw 'Dependency audit reported errors/warnings; no clean-audit result can be inferred.' }
    $vulnerable = @(foreach ($auditProject in $audit.projects) {
        # NuGet omits frameworks entirely when the vulnerable-only query is clean.
        if (-not $auditProject.ContainsKey('frameworks')) { continue }
        foreach ($framework in $auditProject.frameworks) {
        foreach ($kind in @('topLevelPackages','transitivePackages')) { foreach ($package in $framework[$kind]) { if ($null -ne $package -and $package.ContainsKey('vulnerabilities') -and $package.vulnerabilities.Count -gt 0) { $package } } }
    } })
    if ($vulnerable.Count -gt 0 -and (-not $AllowVulnerablePreview -or $Version -notlike '*-*')) { throw 'Dependency advisories block release. Audit saved; only an explicitly allowed prerelease preview can be built.' }
    $publish = Invoke-CliNative dotnet @('publish','Automaton.Cli.csproj','-c','Release','-r',$Runtime,'--self-contained','true','--no-restore','--artifacts-path',$build,
        '--output',$payload,'--disable-build-servers','-p:ContinuousIntegrationBuild=true','-p:PublishTrimmed=false','-p:PublishSingleFile=false','-p:PublishReadyToRun=false','-p:UseSharedCompilation=false',"-p:CliReleaseVersion=$Version") $project -Environment $environment -TimeoutSeconds 600
    $publish.Output | Set-Content -LiteralPath (Join-Path $output "$name-publish.log") -Encoding utf8
    foreach ($forbidden in @('webrtc-apm.dll','voice-models','face-server')) { if (Test-Path -LiteralPath (Join-Path $payload $forbidden)) { throw "Desktop-only asset leaked into CLI publish: $forbidden" } }
    $apphost = if ($Runtime -eq 'win-x64') { 'Automaton.Cli.exe' } else { 'Automaton.Cli' }
    if (-not (Test-Path -LiteralPath (Join-Path $payload $apphost))) { throw 'Published apphost is missing.' }
    $entryPoint = if ($Runtime -eq 'win-x64') { 'automaton.exe' } else { 'automaton' }
    Copy-Item -LiteralPath (Join-Path $payload $apphost) -Destination (Join-Path $payload $entryPoint)
    $runtimeConfig = Get-Content -LiteralPath (Join-Path $payload 'Automaton.Cli.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($runtimeConfig.runtimeOptions.PSObject.Properties.Name -contains 'frameworks') { throw 'Package unexpectedly requires installed shared frameworks.' }
    Copy-Item -LiteralPath (Join-Path $repository 'docs/cli-usage.md') -Destination (Join-Path $payload 'CLI-USAGE.md')
    foreach ($guide in @('cli-packaging.md','cli-production-plan.md','cli-release-acceptance.md','cli-redesign.md','cli-soak.md','cli-completion-audit.md')) {
        $guideText = [IO.File]::ReadAllText((Join-Path $repository ('docs/' + $guide))).Replace('(cli-usage.md', '(CLI-USAGE.md')
        [IO.File]::WriteAllText((Join-Path $payload $guide), $guideText)
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Common.ps1') -Destination $payload
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-Cli.ps1') -Destination $payload
    $assetFile = Join-Path $build 'obj/Automaton.Cli/project.assets.json'
    $assets = Get-Content -LiteralPath $assetFile -Raw | ConvertFrom-Json -AsHashtable
    $inventory = @(); $notices = [Collections.Generic.List[string]]::new()
    $notices.Add('# Third-party package inventory'); $notices.Add('Package identities, NuGet content hashes and declared license metadata from restored packages. Review license terms before redistribution. Runtime files are listed separately in cli-package.json.')
    $licenseFolder = Join-Path $payload 'licenses'; [IO.Directory]::CreateDirectory($licenseFolder) | Out-Null
    # Self-contained framework packs are downloads, not entries in libraries.
    # Include their licenses/notices and package identity alongside NuGet libraries.
    $packageEntries = @{}
    foreach ($entry in $assets.libraries.GetEnumerator()) { $packageEntries[$entry.Key] = $entry.Value }
    foreach ($framework in $runtimeConfig.runtimeOptions.includedFrameworks) {
        $id = $framework.name + '.Runtime.' + $Runtime
        $packagePath = $id.ToLowerInvariant() + '/' + $framework.version
        $hashFile = $null
        foreach ($cache in $assets.packageFolders.Keys) {
            $candidate = Join-Path $cache ($packagePath + '/' + $id.ToLowerInvariant() + '.' + $framework.version + '.nupkg.sha512')
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $hashFile = $candidate; break }
        }
        if ($null -eq $hashFile) { throw "Self-contained runtime package identity unavailable: $id" }
        $packageEntries[$id + '/' + $framework.version] = @{ type='package'; path=$packagePath; sha512=([IO.File]::ReadAllText($hashFile).Trim()) }
    }
    foreach ($entry in $packageEntries.GetEnumerator() | Sort-Object Key) {
        if ($entry.Value.type -ne 'package') { continue }
        $identity = $entry.Key.Split('/'); $license = $null; $licenseType = $null; $licenseFile = $null; $packageRoot = $null
        foreach ($cache in $assets.packageFolders.Keys) { $candidate = Join-Path $cache $entry.Value.path; if (Test-Path -LiteralPath $candidate) { $packageRoot = $candidate; break } }
        if ($null -eq $packageRoot) { throw "Package cache unavailable: $($entry.Key)" }
        $nuspec = Get-ChildItem -LiteralPath $packageRoot -Filter '*.nuspec' | Select-Object -First 1
        $settings = [Xml.XmlReaderSettings]::new(); $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $reader = [Xml.XmlReader]::Create($nuspec.FullName, $settings)
        try { $xml = [Xml.XmlDocument]::new(); $xml.Load($reader) } finally { $reader.Dispose() }
        $licenseNode = $xml.SelectSingleNode('//*[local-name()="metadata"]/*[local-name()="license"]')
        if ($null -ne $licenseNode) {
            $license = $licenseNode.InnerText; $licenseType = $licenseNode.GetAttribute('type')
            if ($licenseNode.GetAttribute('type') -eq 'file') {
                $sourceLicense = [IO.Path]::GetFullPath((Join-Path $packageRoot $license))
                if (-not $sourceLicense.StartsWith([IO.Path]::TrimEndingDirectorySeparator($packageRoot) + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'Package license path escapes its cache.' }
                $licenseFile = 'licenses/' + $identity[0] + '-' + $identity[1] + '-' + [IO.Path]::GetFileName($license)
                Copy-Item -LiteralPath $sourceLicense -Destination (Join-Path $payload $licenseFile)
            }
        }
        else {
            $licenseUrl = $xml.SelectSingleNode('//*[local-name()="metadata"]/*[local-name()="licenseUrl"]')
            if ($null -ne $licenseUrl) { $license = $licenseUrl.InnerText; $licenseType = 'url' }
        }
        # Native graphics packages include notices for their bundled codecs in
        # addition to the package's own license. Preserve both in the archive.
        foreach ($noticeFile in Get-ChildItem -LiteralPath $packageRoot -File | Where-Object { $_.Name -match '^(LICENSE|THIRD.PARTY.NOTICES)(\..+)?$' }) {
            Copy-Item -LiteralPath $noticeFile.FullName -Destination (Join-Path $licenseFolder ($identity[0] + '-' + $identity[1] + '-' + $noticeFile.Name))
        }
        # Some older packages declare only a URL; Core already retains the
        # upstream text under a versioned filename in this payload.
        $retainedLicense = Join-Path $licenseFolder ($identity[0] + '-' + $identity[1] + '.txt')
        if ($licenseType -eq 'url' -and (Test-Path -LiteralPath $retainedLicense -PathType Leaf)) {
            $licenseType = 'retained-file'
            $licenseFile = [IO.Path]::GetRelativePath($payload,$retainedLicense).Replace('\','/')
        }
        $inventory += [ordered]@{ id=$identity[0]; version=$identity[1]; contentHash=$entry.Value.sha512; license=$license; licenseType=$licenseType; licenseFile=$licenseFile }
        $notices.Add("- $($entry.Key): $license")
    }
    $inventory | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $payload 'dependencies.json') -Encoding utf8
    $terminalSource = Join-Path $repository 'src/Automaton.Cli.TerminalGui'
    $terminalArchive = 'sources/Terminal.Gui-1.19.0-automaton.2.zip'
    $source = & (Join-Path $PSScriptRoot 'Test-CliTerminalGuiSource.ps1') -SourceDirectory $terminalSource -ArchivePath (Join-Path $payload $terminalArchive)
    $terminalLicense = 'licenses/Terminal.Gui-1.19.0-automaton.2-MIT.txt'
    Copy-Item -LiteralPath (Join-Path $terminalSource 'LICENSE.MIT.txt') -Destination (Join-Path $payload $terminalLicense)
    @([ordered]@{ id=$source.id; version=$source.version; license=$source.license; licenseFile=$terminalLicense;
        archive=$terminalArchive; archiveSha256=$source.archiveSha256; upstreamCommit=$source.upstreamCommit;
        upstreamArchiveSha256=$source.upstreamArchiveSha256; patchSha256=$source.patchSha256;
        assemblyFile='Terminal.Gui.dll'; assemblySha256=(Get-FileHash -LiteralPath (Join-Path $payload 'Terminal.Gui.dll')).Hash }) |
        ConvertTo-Json -Depth 8 -AsArray | Set-Content -LiteralPath (Join-Path $payload 'source-dependencies.json') -Encoding utf8
    $notices.Add('- Terminal.Gui 1.19.0-automaton.2: MIT; CLI-scoped source backport. Source archive, original notice and provenance are retained in this package; this is not an upstream NuGet release.')
    $notices | Set-Content -LiteralPath (Join-Path $payload 'THIRD-PARTY-NOTICES.md') -Encoding utf8
    $revision = (Invoke-CliNative git @('rev-parse','HEAD') $repository).Output.Trim()
    $dirty = -not [string]::IsNullOrEmpty((Invoke-CliNative git @('status','--porcelain') $repository).Output)
    $commitSeconds = [long](Invoke-CliNative git @('show','-s','--format=%ct','HEAD') $repository).Output.Trim()
    $creationTime = [DateTimeOffset]::FromUnixTimeSeconds($commitSeconds)
    $stamp = [DateTimeOffset]::FromUnixTimeSeconds([Math]::Max(315532800,$commitSeconds))
    & (Join-Path $PSScriptRoot 'New-CliSbom.ps1') -Payload $payload -Version $Version -Runtime $Runtime -SourceRevision $revision -SourceDirty:$dirty -CreationTime $creationTime
    $null = & (Join-Path $PSScriptRoot 'Test-CliSbom.ps1') -Payload $payload -Version $Version -Runtime $Runtime
    $files = @(Get-ChildItem -LiteralPath $payload -Recurse -File | Sort-Object FullName | ForEach-Object {
        [ordered]@{ path=[IO.Path]::GetRelativePath($payload,$_.FullName).Replace('\','/'); bytes=$_.Length; sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    })
    [ordered]@{ schemaVersion=1; product='Automaton.Cli'; version=$Version; runtime=$Runtime; selfContained=$true; entryPoint=$entryPoint;
        sdk=$sdk; sdkPolicy=$pin.sdk; sourceRevision=$revision; sourceDirty=$dirty; advisoryPackages=@($vulnerable | ForEach-Object id);
        buildChecksClean=($vulnerable.Count -eq 0 -and -not $dirty); productionCertified=$false; assets=$files } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $payload 'cli-package.json') -Encoding utf8
    $null = Get-CliPackageManifest $payload
    $archive = Join-Path $output "$name.zip"
    # Filesystem enumeration and copy scheduling are not archive ordering contracts.
    $archivePaths = [string[]]@(Get-ChildItem -LiteralPath $payload -Recurse -File | ForEach-Object {
        [IO.Path]::GetRelativePath($payload,$_.FullName).Replace('\','/')
    })
    [Array]::Sort($archivePaths, [StringComparer]::Ordinal)
    $zip = [IO.Compression.ZipFile]::Open($archive,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($relative in $archivePaths) {
            $fullPath = Join-Path $payload $relative
            $entry = $zip.CreateEntry($relative,[IO.Compression.CompressionLevel]::Optimal)
            # Create mode freezes entry metadata once its output stream opens.
            $entry.LastWriteTime = $stamp
            if ($IsWindows) { $entry.ExternalAttributes = [int][IO.File]::GetAttributes($fullPath) }
            else { $entry.ExternalAttributes = (([int][IO.File]::GetUnixFileMode($fullPath) -bor 0x8000) -shl 16) }
            $fileStream = [IO.File]::OpenRead($fullPath)
            try {
                $entryStream = $entry.Open()
                try { $fileStream.CopyTo($entryStream) } finally { $entryStream.Dispose() }
            } finally { $fileStream.Dispose() }
        }
    } finally { $zip.Dispose() }
    ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash + '  ' + [IO.Path]::GetFileName($archive)) | Set-Content -LiteralPath ($archive + '.sha256') -Encoding ascii
    Write-Output $archive
}
catch {
    # Invoke-CliNative includes captured process output in the terminating error.
    # Retain it before stage cleanup, even when outer redirection is empty.
    $failure = $_
    try {
        if ([IO.Directory]::Exists($output)) {
            $failure | Out-String | Set-Content -LiteralPath (Join-Path $output "$name-build-failure.log") -Encoding utf8
        }
    } catch { } # Logging must not replace the original build failure.
    throw
}
finally { Remove-CliOwnedDirectory $stage ([IO.Path]::GetTempPath()) }
