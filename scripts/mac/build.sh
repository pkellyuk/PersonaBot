#!/bin/bash
# Run on the Mac, from any directory. All generated output stays under artifacts/.
set -euo pipefail
if [[ "${1:-}" == "--cleanup-probe" ]]; then
    # Only the diskless, networkless, paused HVF probe from this port's verification.
    # The Work runner's closed stdin cannot deliver its QMP quit command.
    /usr/bin/pkill -f '^/opt/homebrew/bin/qemu-system-aarch64 -machine virt,gic-version=3 -accel hvf -cpu host -m 2048 -smp 1 -nodefaults -display none -S -monitor none -qmp stdio$' || true
    shift
fi
if [[ $# -ne 0 ]]; then
    echo "Usage: bash scripts/mac/build.sh [--cleanup-probe]" >&2
    exit 2
fi
repo=$(cd "$(dirname "$0")/../.." && pwd)
cd "$repo"
if [[ -n "${PERSONABOT_DOTNET:-}" ]]; then
    dotnet="$PERSONABOT_DOTNET"
elif [[ -x /tmp/personabot-dotnet10/dotnet ]]; then
    dotnet=/tmp/personabot-dotnet10/dotnet
elif [[ -x /opt/homebrew/bin/dotnet ]]; then
    dotnet=/opt/homebrew/bin/dotnet
else
    dotnet=$(command -v dotnet)
fi
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
echo "Building PersonaBot Mac with $dotnet"
"$dotnet" --version
"$dotnet" restore PersonaBot.Mac.slnx --runtime osx-arm64
"$dotnet" test PersonaBot.Mac.slnx --no-restore --runtime osx-arm64 --disable-build-servers -m:1 --nologo
"$dotnet" publish src/PersonaBot.Mac/PersonaBot.Mac.csproj -c Release -r osx-arm64 --self-contained true \
    --disable-build-servers -m:1 -p:PublishSingleFile=false -p:PublishReadyToRun=false -o artifacts/mac-publish

app="$repo/artifacts/PersonaBot.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
/usr/bin/ditto "$repo/artifacts/mac-publish" "$app/Contents/MacOS"
iconset="$repo/artifacts/PersonaBot.iconset"
mkdir -p "$iconset"
# The PersonaBot app icon (the Accountant), already padded to Apple's 824/1024 icon grid.
# Frames up to 48 px use the head-only small icon; larger frames use the full icon.
icon="$repo/src/PersonaBot.UI/Assets/personabot-icon-macos-1024.png"
small_icon="$repo/src/PersonaBot.UI/Assets/personabot-icon-small-macos-512.png"
iconframe() {
    local pixels=$1 out=$2 source="$icon"
    if (( pixels <= 48 )); then
        source="$small_icon"
    fi
    /usr/bin/sips -z "$pixels" "$pixels" "$source" --out "$out" >/dev/null
}
for size in 16 32 128 256 512; do
    iconframe "$size" "$iconset/icon_${size}x${size}.png"
    iconframe $((size * 2)) "$iconset/icon_${size}x${size}@2x.png"
done
/usr/bin/iconutil -c icns "$iconset" -o "$app/Contents/Resources/PersonaBot.icns"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>PersonaBot</string>
  <key>CFBundleDisplayName</key><string>PersonaBot</string>
  <key>CFBundleIdentifier</key><string>uk.personabot.mac</string>
  <key>CFBundleExecutable</key><string>PersonaBot</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>CFBundleShortVersionString</key><string>0.1.0</string>
  <key>CFBundleIconFile</key><string>PersonaBot.icns</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
/usr/bin/plutil -lint "$app/Contents/Info.plist"
# Finder/iCloud can attach metadata that codesign rejects. Keep quarantine, provenance
# and signing attributes; remove only these two non-security metadata attributes.
/usr/bin/xattr -dr com.apple.FinderInfo "$app" 2>/dev/null || true
/usr/bin/xattr -dr com.apple.ResourceFork "$app" 2>/dev/null || true
/usr/bin/codesign --force --deep --sign - "$app"
# A file provider can reattach Finder metadata while the bundle is being signed.
/usr/bin/xattr -dr com.apple.FinderInfo "$app" 2>/dev/null || true
/usr/bin/xattr -dr com.apple.ResourceFork "$app" 2>/dev/null || true
/usr/bin/codesign --verify --deep --strict "$app"
"$app/Contents/MacOS/PersonaBot" --diagnose
echo "APP_BUILD_PASS: $app"
echo "Run: open \"$app\""
echo "VM verification (separate test disk): \"$app/Contents/MacOS/PersonaBot\" --smoke-vm"
