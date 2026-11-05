# Automaton CLI installer for Windows x64.
#
#   irm https://automaton.design/install.ps1 | iex
#
# Runs in the Windows PowerShell 5.1 every Windows 10/11 machine has; PowerShell 7
# is not needed. Installs the self-contained CLI (no .NET needed) for this user:
#   %LOCALAPPDATA%\Programs\Automaton CLI\versions\<version>   one folder per version
# and puts the active version's folder on the user PATH, so "automaton" works in
# any new terminal. Running it again updates to the latest release. Versions sit
# side by side, so a CLI that is already running keeps working.
#
# Optional environment:
#   AUTOMATON_VERSION        install this version instead of the latest
#   AUTOMATON_INSTALL_DIR    where versions live
#   AUTOMATON_DOWNLOAD_BASE  release site (default https://automaton.design)
#   AUTOMATON_NO_PATH=1      leave PATH alone
#
# Your CLI profile (settings, chats) lives elsewhere and is never touched here.
#
# The whole script is one script block invoked on its last line: piped into iex,
# a download cut off part way through runs nothing, nothing leaks into your
# session, and a failure throws instead of closing your PowerShell window.

& {
    Set-StrictMode -Version 2
    $ErrorActionPreference = 'Stop'
    # Windows PowerShell's progress bar slows Invoke-WebRequest down by an order of magnitude.
    $ProgressPreference = 'SilentlyContinue'
    # Windows PowerShell 5.1 still offers TLS 1.0 first; the site needs 1.2 or later.
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    function Say([string]$Message)
    {
        Write-Host "automaton: $Message"
    }

    function Get-Text([string]$Url)
    {
        $response = Invoke-WebRequest -Uri $Url -UseBasicParsing
        if ($response.Content -is [byte[]])
        {
            return [Text.Encoding]::UTF8.GetString($response.Content)
        }

        return [string]$response.Content
    }

    $base = if ($env:AUTOMATON_DOWNLOAD_BASE) { $env:AUTOMATON_DOWNLOAD_BASE.TrimEnd('/') } else { 'https://automaton.design' }
    $root = if ($env:AUTOMATON_INSTALL_DIR) { $env:AUTOMATON_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Programs\Automaton CLI' }
    $root = [IO.Path]::GetFullPath($root)
    $version = $env:AUTOMATON_VERSION
    $rid = 'win-x64'

    # "automaton --version" prints "Automaton CLI <version>+<commit>".
    function Test-Version([string]$Output, [string]$Expected)
    {
        return $Output -match ('(^|\s)Automaton CLI ' + [regex]::Escape($Expected) + '(\+|\s|$)')
    }

    if (-not [Environment]::Is64BitOperatingSystem)
    {
        throw 'automaton: the CLI needs 64-bit Windows.'
    }

    if ([string]::IsNullOrWhiteSpace($version))
    {
        Say 'finding the latest release'
        # One line: version file sha256 bytes
        $pointer = (Get-Text "$base/cli/$rid/latest.txt").Trim()
        $fields = $pointer -split '\s+'
        if ($fields.Count -lt 3)
        {
            throw "automaton: the release pointer was not understood: $pointer"
        }

        $version = $fields[0]
        $file = $fields[1]
        $expected = $fields[2]
    }
    else
    {
        $file = "automaton-cli-$version-$rid.zip"
        $expected = ((Get-Text "$base/cli/$version/$file.sha256").Trim() -split '\s+')[0]
    }

    if ($version -notmatch '^[0-9A-Za-z.-]+$')
    {
        throw "automaton: unexpected version text: $version"
    }

    if ($file -notmatch '^[0-9A-Za-z.-]+\.zip$')
    {
        throw "automaton: unexpected archive name: $file"
    }

    Say "version $version ($rid)"
    $versions = Join-Path $root 'versions'
    $target = Join-Path $versions $version
    $exe = Join-Path $target 'automaton.exe'
    $installed = $false
    if (Test-Path -LiteralPath $exe)
    {
        $installed = Test-Version (& $exe --version 2>$null | Out-String) $version
    }

    if ($installed)
    {
        Say "version $version is already installed; making it active"
    }
    else
    {
        $work = Join-Path ([IO.Path]::GetTempPath()) ('automaton-install-' + [guid]::NewGuid().ToString('N'))
        $stage = Join-Path $versions ('.stage-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($work)
        try
        {
            $archive = Join-Path $work $file
            Say "downloading $file"
            Invoke-WebRequest -Uri "$base/cli/$version/$file" -OutFile $archive -UseBasicParsing
            $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
            if ($actual -ne $expected.ToUpperInvariant())
            {
                throw "automaton: checksum mismatch for $file (expected $expected, got $actual); nothing was installed."
            }

            Say 'checksum verified'
            [void][IO.Directory]::CreateDirectory($stage)
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::ExtractToDirectory($archive, $stage)

            # The CLI must start before it replaces anything. --version reads no profile.
            $check = (& (Join-Path $stage 'automaton.exe') --version 2>&1 | Out-String)
            if ($LASTEXITCODE -ne 0 -or -not (Test-Version $check $version))
            {
                throw "automaton: the downloaded CLI did not start as version $version; nothing was installed. It printed: $check"
            }

            if (Test-Path -LiteralPath $target)
            {
                Remove-Item -LiteralPath $target -Recurse -Force
            }

            Move-Item -LiteralPath $stage -Destination $target
            Say "unpacked to $target"
        }
        finally
        {
            if (Test-Path -LiteralPath $stage)
            {
                Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
            }

            Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # The active version's own folder goes on PATH, swapped on each update. A
    # "current" junction would be simpler, but the .NET host loads its DLLs through
    # the path it was started from: moving a junction under a running CLI would
    # feed it the new version's DLLs part way through. With a real path each CLI
    # keeps its own folder, terminals already open keep the version they started
    # with, and new terminals get the new one.
    [IO.File]::WriteAllText((Join-Path $root 'active.txt'), "$version`r`n")
    Say "active version is now $version"

    # Keep the active version and the one before it, so a terminal opened before
    # this update still works. A version still running is locked; it is left for
    # the next run.
    $older = @(Get-ChildItem -LiteralPath $versions -Directory |
        Where-Object { $_.Name -ne $version -and -not $_.Name.StartsWith('.stage-') } |
        Sort-Object LastWriteTime -Descending | Select-Object -Skip 1)
    foreach ($old in $older)
    {
        try
        {
            Remove-Item -LiteralPath $old.FullName -Recurse -Force
            Say "removed old version $($old.Name)"
        }
        catch
        {
            Say "kept old version $($old.Name) for now (still in use)"
        }
    }

    if ($env:AUTOMATON_NO_PATH -eq '1')
    {
        Say "PATH left alone; run: `"$(Join-Path $target 'automaton.exe')`""
        return
    }

    # Any earlier version of ours comes off PATH; this one goes on.
    $ours = $versions.TrimEnd('\') + '\'
    $swap = {
        param([string]$PathText)
        $kept = @($PathText -split ';' | Where-Object {
            $_ -ne '' -and -not ($_.TrimEnd('\') + '\').StartsWith($ours, [StringComparison]::OrdinalIgnoreCase)
        })
        return (($kept + $target) -join ';')
    }

    # Edit the raw registry value. [Environment]::SetEnvironmentVariable would rewrite
    # the whole user PATH as plain text, expanding every %VARIABLE% in it for good.
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try
    {
        $raw = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $updated = & $swap $raw
        if ($updated -eq $raw.TrimEnd(';'))
        {
            Say 'already on your PATH'
        }
        else
        {
            $key.SetValue('Path', $updated, [Microsoft.Win32.RegistryValueKind]::ExpandString)
            Say "your user PATH now has $target"

            # Tell Explorer, so terminals opened from now on see the new PATH.
            if (-not ('AutomatonInstall.Env' -as [type]))
            {
                Add-Type -Namespace AutomatonInstall -Name Env -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);
'@
            }

            $result = [UIntPtr]::Zero
            [void][AutomatonInstall.Env]::SendMessageTimeout([IntPtr]0xffff, 0x1A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$result)
        }
    }
    finally
    {
        $key.Dispose()
    }

    # This session too, so "automaton" works straight away here.
    $env:Path = & $swap $env:Path

    Say "installed: $((& (Join-Path $target 'automaton.exe') --version 2>$null | Select-Object -First 1))"
    Say 'run: automaton   (terminals that were already open need restarting first)'
}
