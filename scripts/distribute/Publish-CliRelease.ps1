#Requires -Version 7.4
<#
.SYNOPSIS
Builds the public Automaton CLI release for automaton.design and, with -Upload, publishes it.

.DESCRIPTION
For each runtime this runs scripts/cli/Publish-Cli.ps1 (the audited, self-contained
build), then cuts the package down to what the public gets:
  * no internal planning/acceptance docs and no managed-install scripts,
  * no debug symbols (.pdb) and no Automaton XML doc files.
The usage guide, licences, third-party notices and SBOM stay. The package manifest
(cli-package.json) is rebuilt for the remaining files and validated again.

Windows ships as a .zip; Linux as a .tar.gz, so the execute bits survive without
unzip. Output is laid out exactly as the site serves it:
  <out>/site/install.sh, install.ps1, index.html
  <out>/site/cli/<build>/automaton-cli-<build>-<rid>.(zip|tar.gz)[.sha256]
  <out>/site/cli/<rid>/latest.txt     "build file sha256 bytes", read by the installers
  <out>/site/cli/latest.json          the same, for people and tools

Automaton has no version numbers. <build> is the commit and its date, e.g.
a8df8d3-2026-11-05 (Get-AutomatonBuildId), the same string the binaries print
for --version. Releasing means committing, then running this.

-Upload copies the build folder to the server, unpacks and runs the Linux build
there, and only then moves the latest pointers, so a broken build never becomes
"latest". Published build folders are never overwritten, so each commit can be
released once.

.EXAMPLE
pwsh -NoProfile -File scripts/distribute/Publish-CliRelease.ps1
pwsh -NoProfile -File scripts/distribute/Publish-CliRelease.ps1 -Upload -Server deploy@release.example.net
pwsh -NoProfile -File scripts/distribute/Publish-CliRelease.ps1 -SiteOnly -Upload -Server deploy@release.example.net
#>
[CmdletBinding(DefaultParameterSetName = 'Release')]
param(
    [Parameter(ParameterSetName = 'Release')]
    [ValidateSet('win-x64', 'linux-x64')]
    [string[]]$Runtime = @('win-x64', 'linux-x64'),

    [string]$OutputDirectory,

    [switch]$Upload,

    # Re-uploads install.sh, install.ps1 and index.html only.
    [Parameter(Mandatory, ParameterSetName = 'Site')]
    [switch]$SiteOnly,

    [string]$Server = $env:AUTOMATON_RELEASE_SERVER,

    [string]$SiteRoot = '/var/www/automaton.design'
)

if ($Upload -and [string]::IsNullOrWhiteSpace($Server))
{
    throw 'Specify -Server or set AUTOMATON_RELEASE_SERVER when using -Upload.'
}

. (Join-Path $PSScriptRoot '../cli/Common.ps1')
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.ZipFile, System.Formats.Tar
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$siteSource = Join-Path $PSScriptRoot 'site'
# The commit this release is, e.g. a8df8d3-2026-11-05. -SiteOnly ships no build.
$Build = if ($SiteOnly) { '' } else { Get-AutomatonBuildId $repository }

# Files Publish-Cli.ps1 packs for operators that the public release leaves out.
$internalFiles = @(
    'cli-packaging.md', 'cli-production-plan.md', 'cli-release-acceptance.md',
    'cli-redesign.md', 'cli-soak.md', 'cli-completion-audit.md',
    'Install-Cli.ps1', 'Common.ps1')

function Write-Step([string]$Message)
{
    Write-Host ("[{0:HH:mm:ss}] [RELEASE] {1}" -f (Get-Date), $Message)
}

function Invoke-Remote([string]$Command, [int]$TimeoutSeconds = 300)
{
    if ([string]::IsNullOrWhiteSpace($Command))
    {
        throw 'Invoke-Remote: no command.'
    }

    Write-Step "ssh $Server : $Command"
    $result = Invoke-CliNative ssh @('-o', 'BatchMode=yes', $Server, $Command) $repository -TimeoutSeconds $TimeoutSeconds
    return $result.Output
}

function Send-Files([string[]]$Files, [string]$RemoteDirectory)
{
    if ($null -eq $Files -or $Files.Count -eq 0)
    {
        throw 'Send-Files: no files.'
    }

    Write-Step "scp $($Files.Count) file(s) -> $RemoteDirectory"
    $arguments = @('-q', '-o', 'BatchMode=yes') + $Files + @("${Server}:$RemoteDirectory/")
    $null = Invoke-CliNative scp $arguments $repository -TimeoutSeconds 1800
}

# Shell-quotes one argument for the remote POSIX shell.
function Quote([string]$Text)
{
    return "'" + $Text.Replace("'", "'\''") + "'"
}

function Copy-SiteFiles([string]$Site)
{
    foreach ($name in @('install.sh', 'install.ps1', 'index.html'))
    {
        $source = Join-Path $siteSource $name
        if (-not (Test-Path -LiteralPath $source -PathType Leaf))
        {
            throw "Site file missing: $source"
        }

        # LF endings: install.sh is piped into sh, and a CR breaks every line of it.
        $text = [IO.File]::ReadAllText($source).Replace("`r`n", "`n")
        [IO.File]::WriteAllText((Join-Path $Site $name), $text, [Text.UTF8Encoding]::new($false))
    }

    Write-Step 'site files staged (install.sh, install.ps1, index.html)'
}

function Publish-SiteFiles([string]$Site)
{
    $remoteStage = "$SiteRoot/.upload-" + [guid]::NewGuid().ToString('N')
    $null = Invoke-Remote "mkdir -p $(Quote $remoteStage)"
    Send-Files @((Join-Path $Site 'install.sh'), (Join-Path $Site 'install.ps1'), (Join-Path $Site 'index.html')) $remoteStage
    # mv within one filesystem is a rename, so a download never sees half a script.
    $null = Invoke-Remote ("cd $(Quote $remoteStage) && chmod 644 install.sh install.ps1 index.html && " +
        "mv -f install.sh install.ps1 index.html $(Quote $SiteRoot)/ && cd / && rmdir $(Quote $remoteStage)")
    Write-Step 'site files published'
}

function Get-PublicPayload([string]$Archive, [string]$Destination, [string]$Rid)
{
    Write-Step "Get-PublicPayload: entry archive=$Archive rid=$Rid"
    [IO.Compression.ZipFile]::ExtractToDirectory($Archive, $Destination)
    $original = Get-CliPackageManifest $Destination
    if ($original.runtime -ne $Rid -or $original.version -ne $Build)
    {
        throw "Package is $($original.version)/$($original.runtime), expected $Build/$Rid."
    }

    $removed = [Collections.Generic.List[string]]::new()
    foreach ($file in Get-ChildItem -LiteralPath $Destination -Recurse -File -Force)
    {
        $relative = [IO.Path]::GetRelativePath($Destination, $file.FullName).Replace('\', '/')
        $isInternal = $relative -in $internalFiles
        $isSymbols = $file.Extension -eq '.pdb'
        $isOwnDocs = $file.Extension -eq '.xml' -and $file.Name.StartsWith('Automaton.') -and $relative -notmatch '/'
        if (-not ($isInternal -or $isSymbols -or $isOwnDocs))
        {
            continue
        }

        Remove-Item -LiteralPath $file.FullName -Force
        $removed.Add($relative)
    }

    Write-Step "Get-PublicPayload: removed $($removed.Count) non-public file(s): $([string]::Join(', ', $removed))"

    # Rebuild the inventory for what is left; the manifest itself is not listed in it.
    $manifestPath = Join-Path $Destination 'cli-package.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $manifest.assets = @(Get-ChildItem -LiteralPath $Destination -Recurse -File -Force |
        Where-Object { $_.FullName -ne $manifestPath } |
        Sort-Object { [IO.Path]::GetRelativePath($Destination, $_.FullName).Replace('\', '/') } -Culture ([cultureinfo]::InvariantCulture) |
        ForEach-Object {
            [ordered]@{
                path = [IO.Path]::GetRelativePath($Destination, $_.FullName).Replace('\', '/')
                bytes = $_.Length
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            }
        })
    $manifest | Add-Member -NotePropertyName publicRelease -NotePropertyValue $true -Force
    $manifest | Add-Member -NotePropertyName removedForPublicRelease -NotePropertyValue @($removed | Sort-Object) -Force
    $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    $checked = Get-CliPackageManifest $Destination
    Write-Step "Get-PublicPayload: exit, $($checked.assets.Count) files validated"
    return $checked
}

function Test-WindowsPayload([string]$Payload)
{
    if (-not $IsWindows)
    {
        Write-Step 'Test-WindowsPayload: skipped, not on Windows'
        return
    }

    $profileDirectory = Join-Path ([IO.Path]::GetTempPath()) ('automaton-release-profile-' + [guid]::NewGuid().ToString('N'))
    try
    {
        # A missing DOTNET_ROOT proves the bundled runtime is the one that runs.
        $environment = @{ AUTOMATON_CLI_HOME = $profileDirectory; DOTNET_ROOT = (Join-Path $profileDirectory 'no-dotnet'); DOTNET_MULTILEVEL_LOOKUP = '0' }
        $result = Invoke-CliNative (Join-Path $Payload 'automaton.exe') @('--version') $Payload -Environment $environment -TimeoutSeconds 30
        if ($result.Output.Trim() -cne "Automaton CLI $Build")
        {
            throw "automaton.exe --version printed '$($result.Output.Trim())', expected $Build."
        }

        Write-Step "Test-WindowsPayload: automaton.exe --version -> $($result.Output.Trim())"
    }
    finally
    {
        if (Test-Path -LiteralPath $profileDirectory)
        {
            Remove-Item -LiteralPath $profileDirectory -Recurse -Force
        }
    }
}

function Get-SortedRelativePaths([string]$Payload)
{
    $paths = [string[]]@(Get-ChildItem -LiteralPath $Payload -Recurse -File -Force |
        ForEach-Object { [IO.Path]::GetRelativePath($Payload, $_.FullName).Replace('\', '/') })
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    return , $paths
}

function New-ZipArchive([string]$Payload, [string]$Archive, [DateTimeOffset]$Stamp)
{
    $zip = [IO.Compression.ZipFile]::Open($Archive, [IO.Compression.ZipArchiveMode]::Create)
    try
    {
        foreach ($relative in (Get-SortedRelativePaths $Payload))
        {
            $entry = $zip.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $Stamp
            $source = [IO.File]::OpenRead((Join-Path $Payload $relative))
            try
            {
                $target = $entry.Open()
                try { $source.CopyTo($target) } finally { $target.Dispose() }
            }
            finally
            {
                $source.Dispose()
            }
        }
    }
    finally
    {
        $zip.Dispose()
    }
}

function Test-ElfExecutable([string]$Path)
{
    # Shared libraries need no execute bit; the apphosts and createdump do.
    if ([IO.Path]::GetFileName($Path) -match '\.so(\.|$)')
    {
        return $false
    }

    $stream = [IO.File]::OpenRead($Path)
    try
    {
        $magic = [byte[]]::new(4)
        if ($stream.Read($magic, 0, 4) -ne 4)
        {
            return $false
        }

        return $magic[0] -eq 0x7F -and $magic[1] -eq 0x45 -and $magic[2] -eq 0x4C -and $magic[3] -eq 0x46
    }
    finally
    {
        $stream.Dispose()
    }
}

function New-TarGzArchive([string]$Payload, [string]$Archive, [DateTimeOffset]$Stamp)
{
    $fileMode = [IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead'
    $execMode = [IO.UnixFileMode]'UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute'
    $executables = [Collections.Generic.List[string]]::new()
    $paths = Get-SortedRelativePaths $Payload
    $directories = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($relative in $paths)
    {
        for ($parent = [IO.Path]::GetDirectoryName($relative); $parent; $parent = [IO.Path]::GetDirectoryName($parent))
        {
            [void]$directories.Add($parent.Replace('\', '/'))
        }
    }

    $fileStream = [IO.File]::Create($Archive)
    try
    {
        $gzip = [IO.Compression.GZipStream]::new($fileStream, [IO.Compression.CompressionLevel]::Optimal)
        try
        {
            $writer = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Pax, $false)
            try
            {
                foreach ($directory in $directories)
                {
                    $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::Directory, $directory + '/')
                    $entry.Mode = $execMode
                    $entry.ModificationTime = $Stamp
                    $writer.WriteEntry($entry)
                }

                foreach ($relative in $paths)
                {
                    $full = Join-Path $Payload $relative
                    $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, $relative)
                    $isExecutable = Test-ElfExecutable $full
                    $entry.Mode = if ($isExecutable) { $execMode } else { $fileMode }
                    $entry.ModificationTime = $Stamp
                    if ($isExecutable)
                    {
                        $executables.Add($relative)
                    }

                    $data = [IO.File]::OpenRead($full)
                    try
                    {
                        $entry.DataStream = $data
                        $writer.WriteEntry($entry)
                    }
                    finally
                    {
                        $data.Dispose()
                    }
                }
            }
            finally
            {
                $writer.Dispose()
            }
        }
        finally
        {
            $gzip.Dispose()
        }
    }
    finally
    {
        $fileStream.Dispose()
    }

    if ('automaton' -notin $executables -or 'Automaton.Cli' -notin $executables)
    {
        throw "Linux archive is missing an executable apphost; marked executable: $([string]::Join(', ', $executables))"
    }

    Write-Step "New-TarGzArchive: executable entries: $([string]::Join(', ', $executables))"
}

function Write-Checksum([string]$Archive)
{
    $hash = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash.ToLowerInvariant()
    # sha256sum -c format, LF only.
    [IO.File]::WriteAllText($Archive + '.sha256', "$hash  $([IO.Path]::GetFileName($Archive))`n", [Text.UTF8Encoding]::new($false))
    return $hash
}

# ---------------------------------------------------------------------------

if (-not $OutputDirectory)
{
    $OutputDirectory = if ($SiteOnly) { Join-Path $repository 'artifacts/release/site-only' } else { Join-Path $repository "artifacts/release/$Build" }
}

$output = [IO.Path]::GetFullPath($OutputDirectory)
$site = Join-Path $output 'site'
Write-Step "entry: build=$Build runtimes=$([string]::Join(',', $Runtime)) upload=$Upload siteOnly=$SiteOnly output=$output"

if ($SiteOnly)
{
    [IO.Directory]::CreateDirectory($site) | Out-Null
    Copy-SiteFiles $site
    if ($Upload)
    {
        Publish-SiteFiles $site
    }

    Write-Step 'exit: site files done'
    return
}

if ($Upload)
{
    # A public build must say exactly which commit it came from.
    $status = (Invoke-CliNative git @('status', '--porcelain') $repository).Output
    if (-not [string]::IsNullOrWhiteSpace($status))
    {
        throw "The working tree has uncommitted changes; commit them before an uploaded release.`n$status"
    }
}

if (Test-Path -LiteralPath $output)
{
    throw "Output directory already exists: $output. Remove it, or commit and release the new commit."
}

$buildSite = Join-Path $site "cli/$Build"
[IO.Directory]::CreateDirectory($buildSite) | Out-Null
Copy-SiteFiles $site
$builds = Join-Path $output 'build'
$commitSeconds = [long](Invoke-CliNative git @('show', '-s', '--format=%ct', 'HEAD') $repository).Output.Trim()
$stamp = [DateTimeOffset]::FromUnixTimeSeconds([Math]::Max(315532800, $commitSeconds))
$released = [ordered]@{}

foreach ($rid in $Runtime)
{
    Write-Step "building $rid (Publish-Cli.ps1, several minutes)"
    $built = & (Join-Path $repository 'scripts/cli/Publish-Cli.ps1') -Runtime $rid -BuildId $Build -OutputDirectory (Join-Path $builds $rid)
    $zip = @($built | Where-Object { $_ -is [string] -and $_.EndsWith('.zip') })[-1]
    if (-not $zip -or -not (Test-Path -LiteralPath $zip -PathType Leaf))
    {
        throw "Publish-Cli.ps1 produced no archive for $rid."
    }

    Write-Step "built $zip"
    $payload = Join-Path $output "payload/$rid"
    $manifest = Get-PublicPayload $zip $payload $rid
    if ($manifest.sourceDirty -and $Upload)
    {
        throw 'The build recorded a dirty source tree; refusing to publish it.'
    }

    if ($rid -eq 'win-x64')
    {
        Test-WindowsPayload $payload
        $fileName = "automaton-cli-$Build-$rid.zip"
        New-ZipArchive $payload (Join-Path $buildSite $fileName) $stamp
    }
    else
    {
        $fileName = "automaton-cli-$Build-$rid.tar.gz"
        New-TarGzArchive $payload (Join-Path $buildSite $fileName) $stamp
    }

    $archive = Join-Path $buildSite $fileName
    $hash = Write-Checksum $archive
    $bytes = (Get-Item -LiteralPath $archive).Length
    $released[$rid] = [ordered]@{ file = $fileName; url = "/cli/$Build/$fileName"; sha256 = $hash; bytes = $bytes; sourceRevision = $manifest.sourceRevision }
    $pointerDirectory = Join-Path $site "cli/$rid"
    [IO.Directory]::CreateDirectory($pointerDirectory) | Out-Null
    [IO.File]::WriteAllText((Join-Path $pointerDirectory 'latest.txt'), "$Build $fileName $hash $bytes`n", [Text.UTF8Encoding]::new($false))
    Write-Step ("{0}: {1} {2:N1} MB sha256 {3}" -f $rid, $fileName, ($bytes / 1MB), $hash)
}

$latest = [ordered]@{ product = 'Automaton CLI'; build = $Build; commit = @($released.Values)[0].sourceRevision; released = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'); runtimes = $released }
$latest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $site 'cli/latest.json') -Encoding utf8
Write-Step "release laid out under $site"

if (-not $Upload)
{
    Write-Step 'exit: built only; add -Upload to publish'
    return
}

$remoteBuild = "$SiteRoot/cli/$Build"
$exists = Invoke-Remote "if [ -e $(Quote $remoteBuild) ]; then echo EXISTS; fi"
if ($exists.Contains('EXISTS'))
{
    throw "Build $Build is already published at $remoteBuild; published builds are immutable. Commit, then release the new commit."
}

# Upload into a hidden folder, then rename it into place.
$remoteStage = "$SiteRoot/cli/.upload-$Build-" + [guid]::NewGuid().ToString('N')
$null = Invoke-Remote "mkdir -p $(Quote $remoteStage)"
Send-Files @(Get-ChildItem -LiteralPath $buildSite -File | ForEach-Object FullName) $remoteStage
$null = Invoke-Remote "chmod 644 $(Quote $remoteStage)/* && chmod 755 $(Quote $remoteStage) && mv $(Quote $remoteStage) $(Quote $remoteBuild)"

if ($released.Contains('linux-x64'))
{
    # The server is Linux x64: prove the archive unpacks with its execute bits and
    # starts there before anyone is pointed at it.
    $linux = $released['linux-x64']
    $check = Invoke-Remote ("set -e; t=`$(mktemp -d); trap 'rm -rf `"`$t`"' EXIT; " +
        "cd $(Quote $remoteBuild) && sha256sum -c $(Quote ($linux.file + '.sha256')) && " +
        "tar -xzf $(Quote $linux.file) -C `"`$t`" && AUTOMATON_CLI_HOME=`"`$t/profile`" `"`$t/automaton`" --version") 120
    if (-not ($check -split "`n" | ForEach-Object { $_.Trim() }).Contains("Automaton CLI $Build"))
    {
        throw "The Linux build did not report $Build on the server: $check"
    }

    Write-Step "server check passed: $($check.Trim() -replace '\s+', ' ')"
}

Publish-SiteFiles $site

# Pointers last: until they move, installers keep getting the previous release.
$pointerStage = "$SiteRoot/cli/.pointers-" + [guid]::NewGuid().ToString('N')
$null = Invoke-Remote "mkdir -p $(Quote $pointerStage)"
$moves = [Collections.Generic.List[string]]::new()
foreach ($rid in $released.Keys)
{
    $staged = Join-Path $output "pointer-$rid.txt"
    Copy-Item -LiteralPath (Join-Path $site "cli/$rid/latest.txt") -Destination $staged
    Send-Files @($staged) $pointerStage
    $moves.Add("mkdir -p $(Quote "$SiteRoot/cli/$rid") && mv -f $(Quote "$pointerStage/pointer-$rid.txt") $(Quote "$SiteRoot/cli/$rid/latest.txt")")
}

Send-Files @((Join-Path $site 'cli/latest.json')) $pointerStage
$moves.Add("mv -f $(Quote "$pointerStage/latest.json") $(Quote "$SiteRoot/cli/latest.json")")
$moves.Add("chmod 644 $(Quote "$SiteRoot/cli/latest.json") $(Quote $SiteRoot)/cli/*/latest.txt")
$moves.Add("rmdir $(Quote $pointerStage)")
$null = Invoke-Remote ([string]::Join(' && ', $moves))
Write-Step "exit: published $Build for $(@($released.Keys) -join ', ')"
