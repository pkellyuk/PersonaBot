<#
    Fetches Termux's proot, its loader and the two libraries it needs, for the Phase 0
    feasibility probe (ANDROID.md §5). Every download is pinned by SHA-256.

    Android 10+ will not exec files from an app's data directory, so everything goes into
    jniLibs/<abi>/lib*.so and is executed from the app's native library directory:
      libproot.so          proot itself (its NEEDED libtalloc.so.2 is patched to libtalloc.so,
                           because the APK only packages files named lib*.so)
      libproot-loader.so   proot's ELF loader, found through PROOT_LOADER
      libtalloc.so         talloc 2.5.0
      libandroid-shmem.so  Termux's System V shared memory shim

    Termux removes superseded versions from its pool. If a download returns 404, update the
    pins below from https://packages.termux.dev/apt/termux-main/dists/stable/main/binary-<arch>/Packages.
#>
[CmdletBinding()]
param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\jniLibs')
)

$ErrorActionPreference = 'Stop'
$repository = 'https://packages.termux.dev/apt/termux-main/'
$termuxRoot = 'data/data/com.termux/files/usr'

$packages = @(
    @{ Abi = 'x86_64';    Name = 'proot';            Path = 'pool/main/p/proot/proot_5.1.107.102_x86_64.deb';                      Sha = '2497064226c15971be8131c7facead94a06c225347796326a383c832dca57758' },
    @{ Abi = 'x86_64';    Name = 'libtalloc';        Path = 'pool/main/libt/libtalloc/libtalloc_2.5.0_x86_64.deb';                 Sha = 'b8c6d95f20075dc1f9ec6573575b2444e8d526e48e0d8d6d5cf4e071e6e06530' },
    @{ Abi = 'x86_64';    Name = 'libandroid-shmem'; Path = 'pool/main/liba/libandroid-shmem/libandroid-shmem_0.7_x86_64.deb';     Sha = 'ffa9e4c87467b158b148d0ff92dda796aa038276c2075af3269cdcdb06f25797' },
    @{ Abi = 'arm64-v8a'; Name = 'proot';            Path = 'pool/main/p/proot/proot_5.1.107.102_aarch64.deb';                     Sha = '10a394b585c2fc2b2c8502544f4e5f1be581dc8bfff79e8ba62f16207423e030' },
    @{ Abi = 'arm64-v8a'; Name = 'libtalloc';        Path = 'pool/main/libt/libtalloc/libtalloc_2.5.0_aarch64.deb';                Sha = '556591f43bb773ad8777e1a29522640866a55f95dab71914418b94a8c58ad5a7' },
    @{ Abi = 'arm64-v8a'; Name = 'libandroid-shmem'; Path = 'pool/main/liba/libandroid-shmem/libandroid-shmem_0.7_aarch64.deb';    Sha = '0da3a24d558b93c92bcf8d611e0826a99ff96e396b148e6cdf33b47c47c57ff6' }
)

function Write-Step([string]$Message)
{
    Write-Host "[fetch-proot] $Message"
}

function Get-VerifiedPackage([hashtable]$Package, [string]$WorkRoot)
{
    if ($null -eq $Package) { throw 'Package is required.' }
    if ([string]::IsNullOrWhiteSpace($WorkRoot)) { throw 'WorkRoot is required.' }

    Write-Step "Downloading $($Package.Path)"
    $folder = Join-Path $WorkRoot "$($Package.Abi)\$($Package.Name)"
    New-Item -ItemType Directory -Force $folder | Out-Null
    $deb = Join-Path $folder 'package.deb'
    Invoke-WebRequest -Uri ($repository + $Package.Path) -OutFile $deb -UseBasicParsing

    $actual = (Get-FileHash -Algorithm SHA256 $deb).Hash.ToLowerInvariant()
    if ($actual -ne $Package.Sha)
    {
        throw "SHA-256 mismatch for $($Package.Path): expected $($Package.Sha), got $actual."
    }
    Write-Step "Verified $($Package.Name) ($($Package.Abi)) sha256=$actual"

    # Windows' bsdtar reads both the .deb (ar) container and the xz data archive.
    $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
    & $tar -xf $deb -C $folder
    if ($LASTEXITCODE -ne 0) { throw "Could not open $deb." }
    $data = Get-ChildItem $folder -Filter 'data.tar.*' | Select-Object -First 1
    if ($null -eq $data) { throw "No data archive inside $deb." }
    & $tar -xf $data.FullName -C $folder
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $($data.Name) from $deb." }
    return (Join-Path $folder $termuxRoot)
}

function Set-TallocDependency([string]$Path)
{
    if (-not (Test-Path $Path)) { throw "Missing $Path." }

    # Same-length-or-shorter in-place edit of .dynstr: "libtalloc.so.2" -> "libtalloc.so" + NULs.
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $needle = [System.Text.Encoding]::ASCII.GetBytes("libtalloc.so.2`0")
    $replacement = [System.Text.Encoding]::ASCII.GetBytes("libtalloc.so`0`0`0")
    $hits = @()
    for ($i = 0; $i -le $bytes.Length - $needle.Length; $i++)
    {
        $found = $true
        for ($j = 0; $j -lt $needle.Length; $j++)
        {
            if ($bytes[$i + $j] -ne $needle[$j]) { $found = $false; break }
        }
        if ($found) { $hits += $i }
    }
    if ($hits.Count -ne 1) { throw "Expected one libtalloc.so.2 reference in $Path, found $($hits.Count)." }
    [Array]::Copy($replacement, 0, $bytes, $hits[0], $replacement.Length)
    [System.IO.File]::WriteAllBytes($Path, $bytes)
    Write-Step "Patched NEEDED libtalloc.so.2 -> libtalloc.so at offset $($hits[0]) in $Path"
}

Write-Step "Destination: $Destination"
$work = Join-Path ([System.IO.Path]::GetTempPath()) ("personabot-proot-" + [Guid]::NewGuid().ToString('N'))
try
{
    $roots = @{}
    foreach ($package in $packages)
    {
        $roots["$($package.Abi)/$($package.Name)"] = Get-VerifiedPackage $package $work
    }

    foreach ($abi in @('x86_64', 'arm64-v8a'))
    {
        $target = Join-Path $Destination $abi
        New-Item -ItemType Directory -Force $target | Out-Null
        Copy-Item (Join-Path $roots["$abi/proot"] 'bin/proot') (Join-Path $target 'libproot.so') -Force
        Copy-Item (Join-Path $roots["$abi/proot"] 'libexec/proot/loader') (Join-Path $target 'libproot-loader.so') -Force
        Copy-Item (Join-Path $roots["$abi/libtalloc"] 'lib/libtalloc.so.2.5.0') (Join-Path $target 'libtalloc.so') -Force
        Copy-Item (Join-Path $roots["$abi/libandroid-shmem"] 'lib/libandroid-shmem.so') (Join-Path $target 'libandroid-shmem.so') -Force
        Set-TallocDependency (Join-Path $target 'libproot.so')
        Write-Step "Wrote $abi binaries to $target"
    }
}
finally
{
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
Write-Step 'Done.'
