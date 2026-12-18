param(
    [string]$MsysRoot = "$env:LOCALAPPDATA\PersonaBot\GpuBuild\msys64",
    [string]$SourceDirectory = "$env:LOCALAPPDATA\PersonaBot\GpuBuild\qemu-source",
    [string]$InstallDirectory = "$PSScriptRoot\..\..\artifacts\qemu-shared-gpu",
    [int]$Jobs = 12
)

$ErrorActionPreference = 'Stop'
# Includes the upstream EGL callback context fix (02e8b5ecfe9a) and WHPX reset handling.
$sourceCommit = 'e9fa1f66f0d47c74b6766e1b8b87ad7c2a9394d5'
$SourceDirectory = [IO.Path]::GetFullPath($SourceDirectory)
$InstallDirectory = [IO.Path]::GetFullPath($InstallDirectory)
$bash = Join-Path $MsysRoot 'usr\bin\bash.exe'
if (!(Test-Path -LiteralPath $bash)) { throw 'Install an MSYS2 UCRT64 environment first (see scripts/qemu/README.md).' }
foreach ($path in @($SourceDirectory, $InstallDirectory)) {
    if ($path.Contains("'")) { throw 'Build paths containing an apostrophe are not supported.' }
}
if (!(Test-Path -LiteralPath (Join-Path $SourceDirectory '.git'))) {
    git -c core.autocrlf=false init $SourceDirectory
    if ($LASTEXITCODE) { throw 'Could not create the QEMU checkout.' }
    git -C $SourceDirectory config core.autocrlf false
    git -C $SourceDirectory remote add origin https://github.com/qemu/qemu.git
    git -C $SourceDirectory fetch --depth 1 origin $sourceCommit
    if ($LASTEXITCODE) { throw 'QEMU source download failed.' }
    git -C $SourceDirectory checkout --detach $sourceCommit
    if ($LASTEXITCODE) { throw 'Could not select the pinned QEMU source.' }
}
if ((git -C $SourceDirectory rev-parse HEAD).Trim() -ne $sourceCommit) {
    throw "The QEMU source must be at $sourceCommit. The script does not overwrite another checkout."
}
$runtimePatch = Join-Path $PSScriptRoot 'windows-egl-readback.patch'
git -C $SourceDirectory apply --reverse --check $runtimePatch 2>$null
$runtimePatched = $LASTEXITCODE -eq 0
if ($runtimePatched) {
    # Compare the whole runtime diff with the reviewed patch; refuse additional local edits.
    $actualPatch = (git -C $SourceDirectory diff HEAD -- . ':(exclude)meson.build') -join "`n"
    $expectedPatch = [IO.File]::ReadAllText($runtimePatch).Replace("`r`n", "`n").TrimEnd()
    if ($actualPatch.TrimEnd() -ne $expectedPatch) { throw 'The QEMU runtime contains edits beyond the checked-in patch.' }
} else {
    git -C $SourceDirectory diff --quiet HEAD -- . ':(exclude)meson.build'
    if ($LASTEXITCODE) { throw 'The QEMU source has local edits. Preserve those edits before building.' }
    git -C $SourceDirectory apply --check $runtimePatch
    if ($LASTEXITCODE) { throw 'The Windows EGL patch does not apply to this checkout.' }
    git -C $SourceDirectory apply $runtimePatch
    if ($LASTEXITCODE) { throw 'Could not apply the Windows EGL patch.' }
}
# Windows does not need the symlink tree for running uninstalled Linux builds. Use the real
# installed binaries, avoiding any requirement to enable Developer Mode or run the build as admin.
$mesonPath = Join-Path $SourceDirectory 'meson.build'
$upstreamMeson = ((git -C $SourceDirectory show HEAD:meson.build) -join "`n").TrimEnd()
$hook = "meson.add_postconf_script(find_program('scripts/symlink-install-tree.py'))"
$patchedMeson = $upstreamMeson.Replace($hook, "if host_machine.system() != 'windows'`n  $hook`nendif")
$currentMeson = [IO.File]::ReadAllText($mesonPath).Replace("`r`n", "`n").TrimEnd()
if ($currentMeson -ne $upstreamMeson -and $currentMeson -ne $patchedMeson) {
    throw 'meson.build contains other edits; the script will not overwrite them.'
}
[IO.File]::WriteAllText($mesonPath, $patchedMeson + "`n", [Text.UTF8Encoding]::new($false))

$env:MSYSTEM = 'UCRT64'
$env:CHERE_INVOKING = '1'
$sourceUnix = $SourceDirectory.Replace('\', '/') -replace '^([A-Za-z]):', '/$1'
$installUnix = $InstallDirectory.Replace('\', '/') -replace '^([A-Za-z]):', '/$1'
$buildScript = @'
set -euo pipefail
export PATH=/ucrt64/bin:/usr/bin:$PATH
# QEMU's configure honours $PYTHON; a Windows-wide PYTHON (often a folder, not an executable)
# would replace MSYS2's own Python, so build with the UCRT64 one.
unset PYTHON
cd '__SOURCE__'
mkdir -p build-personabot-gpu
cd build-personabot-gpu
../configure --target-list=x86_64-softmmu,aarch64-softmmu --prefix='__INSTALL__' \
    --enable-whpx --enable-opengl --enable-virglrenderer --enable-slirp \
    --enable-vnc --disable-gtk --disable-sdl --disable-docs \
    --disable-werror --disable-guest-agent --disable-debug-info --disable-rust
ninja -j __JOBS__ qemu-system-x86_64.exe qemu-system-aarch64.exe qemu-img.exe
ninja install
'@.Replace('__SOURCE__', $sourceUnix).Replace('__INSTALL__', $installUnix).Replace('__JOBS__', [string]$Jobs)
$scriptPath = Join-Path $SourceDirectory 'build-personabot-gpu.sh'
[IO.File]::WriteAllText($scriptPath, $buildScript.Replace("`r`n", "`n"), [Text.UTF8Encoding]::new($false))
$scriptUnix = $scriptPath.Replace('\', '/') -replace '^([A-Za-z]):', '/$1'
# Keep the pinned base patch reusable across branches and existing build trees.
$previewPatch = Join-Path $PSScriptRoot 'windows-preview.patch'
git -C $SourceDirectory apply $previewPatch
if ($LASTEXITCODE) { throw 'Could not apply the desktop preview patch.' }
try {
    & $bash -lc "bash '$scriptUnix'"
    if ($LASTEXITCODE) { throw 'QEMU build failed. See the output and build-personabot-gpu/meson-logs.' }
} finally {
    git -C $SourceDirectory apply --reverse $previewPatch
    if ($LASTEXITCODE) { throw 'Could not restore the base EGL source.' }
}

# Keep the runtime self-contained; never depend on a development shell's PATH at app launch.
$runtimeBin = $InstallDirectory # QEMU's Windows layout installs executables at the prefix root.
Get-ChildItem -LiteralPath (Join-Path $MsysRoot 'ucrt64\bin') -Filter '*.dll' -File |
    Copy-Item -Destination $runtimeBin
Copy-Item -LiteralPath (Join-Path $MsysRoot 'ucrt64\share\licenses') -Destination (Join-Path $InstallDirectory 'share') -Recurse -Force
Copy-Item -LiteralPath (Join-Path $SourceDirectory 'COPYING') -Destination (Join-Path $InstallDirectory 'COPYING.QEMU')
Copy-Item -LiteralPath $previewPatch -Destination $InstallDirectory
Copy-Item -LiteralPath $runtimePatch -Destination $InstallDirectory
Copy-Item -LiteralPath $PSCommandPath -Destination $InstallDirectory
@{
    SourceRepository = 'https://github.com/qemu/qemu'
    SourceCommit = $sourceCommit
    RequiredFix = '02e8b5ecfe9abdab88a156f6e9370d22b8436a47'
    LocalBuildChange = 'Windows headless EGL shared contexts and GLES framebuffer allocation; 60 Hz VNC with damage wakeup; skip build-tree symlinks'
    PreviewPatchSha256 = (Get-FileHash -LiteralPath $previewPatch -Algorithm SHA256).Hash
    RuntimePatchSha256 = (Get-FileHash -LiteralPath $runtimePatch -Algorithm SHA256).Hash
    BuiltUtc = [DateTimeOffset]::UtcNow.ToString('O')
    Target = 'x86_64-softmmu,aarch64-softmmu'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $InstallDirectory 'personabot-build.json') -Encoding utf8
Write-Host "Built shared-GPU QEMU: $(Join-Path $runtimeBin 'qemu-system-x86_64.exe')"
