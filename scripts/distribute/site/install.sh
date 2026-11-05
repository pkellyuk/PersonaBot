#!/bin/sh
# Automaton CLI installer for Linux x64.
#
#   curl -fsSL https://automaton.design/install.sh | sh
#
# Installs the self-contained CLI (no .NET needed) for the current user:
#   ~/.local/share/automaton-cli/versions/<version>   one folder per version
#   ~/.local/share/automaton-cli/current              symlink to the active version
#   ~/.local/bin/automaton                            symlink to current/automaton
# Running it again updates to the latest release; versions sit side by side, so
# a CLI that is already running keeps working while the link moves.
#
# Optional environment:
#   AUTOMATON_VERSION        install this version instead of the latest
#   AUTOMATON_INSTALL_DIR    where versions live (default ~/.local/share/automaton-cli)
#   AUTOMATON_BIN_DIR        where the automaton command goes (default ~/.local/bin)
#   AUTOMATON_DOWNLOAD_BASE  release site (default https://automaton.design)
#
# Your CLI profile (settings, chats) lives elsewhere and is never touched here.
#
# Everything runs inside main(), called on the last line, so a download cut off
# part way through runs nothing.

set -eu

say() {
    printf 'automaton: %s\n' "$*"
}

fail() {
    printf 'automaton: error: %s\n' "$*" >&2
    exit 1
}

need() {
    command -v "$1" >/dev/null 2>&1 || fail "'$1' is required but was not found"
}

# Prints a URL's body on stdout.
fetch() {
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --retry 3 "$1"
    elif command -v wget >/dev/null 2>&1; then
        wget -qO- "$1"
    else
        fail "curl or wget is required to download the CLI"
    fi
}

# Saves a URL to a file.
fetch_to() {
    if command -v curl >/dev/null 2>&1; then
        curl -fSL --retry 3 --progress-bar -o "$2" "$1"
    else
        wget -q --show-progress -O "$2" "$1" 2>/dev/null || wget -qO "$2" "$1"
    fi
}

sha256_of() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | cut -d ' ' -f 1
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$1" | cut -d ' ' -f 1
    else
        fail "sha256sum or shasum is required to verify the download"
    fi
}

# "automaton --version" prints "Automaton CLI <version>+<commit>".
is_version() {
    case "$1" in
        *"Automaton CLI $2+"*|*"Automaton CLI $2"|*"Automaton CLI $2 "*) return 0 ;;
    esac
    return 1
}

main() {
    base="${AUTOMATON_DOWNLOAD_BASE:-https://automaton.design}"
    base="${base%/}"
    root="${AUTOMATON_INSTALL_DIR:-$HOME/.local/share/automaton-cli}"
    bindir="${AUTOMATON_BIN_DIR:-$HOME/.local/bin}"
    version="${AUTOMATON_VERSION:-}"

    os="$(uname -s)"
    arch="$(uname -m)"
    [ "$os" = "Linux" ] || fail "this installer is for Linux; on Windows run: irm $base/install.ps1 | iex"
    case "$arch" in
        x86_64|amd64) rid="linux-x64" ;;
        *) fail "no release for $arch yet; only x86_64 is built" ;;
    esac
    if ldd --version 2>&1 | grep -qi musl; then
        fail "this system uses musl libc (Alpine and similar); the CLI is built for glibc"
    fi
    need tar
    need gzip
    need mktemp
    need uname

    if [ -z "$version" ]; then
        say "finding the latest release"
        pointer="$(fetch "$base/cli/$rid/latest.txt")" || fail "could not read $base/cli/$rid/latest.txt"
        # One line: version file sha256 bytes
        set -- $pointer
        [ "$#" -ge 3 ] || fail "the release pointer was not understood: $pointer"
        version="$1"
        file="$2"
        expected="$3"
    else
        file="automaton-cli-$version-$rid.tar.gz"
        sums="$(fetch "$base/cli/$version/$file.sha256")" || fail "version $version was not found on $base"
        set -- $sums
        expected="$1"
    fi
    case "$version" in
        *[!0-9A-Za-z.-]*|'') fail "unexpected version text: $version" ;;
    esac
    case "$file" in
        */*|*..*) fail "unexpected archive name: $file" ;;
    esac
    expected="$(printf '%s' "$expected" | tr 'A-F' 'a-f')"
    say "version $version ($rid)"

    target="$root/versions/$version"
    if [ -x "$target/automaton" ] && is_version "$("$target/automaton" --version 2>/dev/null)" "$version"; then
        say "version $version is already installed; making it active"
    else
        work="$(mktemp -d "${TMPDIR:-/tmp}/automaton-install.XXXXXX")"
        # Removed however main() ends; the trap holds the literal path.
        trap "rm -rf '$work'" EXIT INT TERM

        say "downloading $file"
        fetch_to "$base/cli/$version/$file" "$work/$file" || fail "download failed: $base/cli/$version/$file"
        actual="$(sha256_of "$work/$file")"
        [ "$actual" = "$expected" ] || fail "checksum mismatch for $file (expected $expected, got $actual); nothing was installed"
        say "checksum verified"

        mkdir -p "$root/versions"
        stage="$root/versions/.stage-$$"
        rm -rf "$stage"
        mkdir -p "$stage"
        tar -xzf "$work/$file" -C "$stage" || { rm -rf "$stage"; fail "could not unpack $file"; }

        # The CLI must start before it replaces anything. --version reads no profile.
        if ! check="$("$stage/automaton" --version 2>&1)" || ! is_version "$check" "$version"; then
            rm -rf "$stage"
            case "$check" in
                *ICU*|*icu*) fail "the CLI needs the ICU library: install libicu (apt install libicu-dev, dnf install libicu) and run this again" ;;
            esac
            fail "the downloaded CLI did not start as version $version; nothing was installed. It printed: $check"
        fi

        rm -rf "$target"
        mv "$stage" "$target"
        say "unpacked to $target"
    fi

    # Swap the active version with one rename so nothing ever sees it half-made.
    # A "current" that is a real folder is a copy made by hand. Keep it, as the
    # version to roll back to, rather than linking inside it.
    if [ -d "$root/current" ] && [ ! -L "$root/current" ]; then
        kept="unmanaged-$(date +%Y%m%d%H%M%S)"
        mv "$root/current" "$root/versions/$kept"
        say "moved the existing hand-made install to $root/versions/$kept"
    fi

    # -T stops mv treating the old link as a directory to move into; where mv
    # lacks -T, ln -n replaces the old link in place instead.
    ln -sfn "versions/$version" "$root/current.new"
    if ! mv -Tf "$root/current.new" "$root/current" 2>/dev/null; then
        rm -f "$root/current.new"
        ln -sfn "versions/$version" "$root/current"
    fi

    mkdir -p "$bindir"
    ln -sfn "$root/current/automaton" "$bindir/automaton"
    say "linked $bindir/automaton"

    # Keep the active version and the one before it, for a quick roll back.
    previous=""
    for dir in $(ls -1t "$root/versions" 2>/dev/null); do
        case "$dir" in .stage-*) continue ;; esac
        [ "$dir" = "$version" ] && continue
        if [ -z "$previous" ]; then
            previous="$dir"
            continue
        fi
        rm -rf "$root/versions/$dir"
        say "removed old version $dir"
    done

    say "installed: $("$bindir/automaton" --version 2>/dev/null | head -n 1)"
    case ":$PATH:" in
        *":$bindir:"*)
            say "run: automaton"
            ;;
        *)
            say "$bindir is not on your PATH. Add it, e.g.:"
            say "  echo 'export PATH=\"$bindir:\$PATH\"' >> ~/.profile && . ~/.profile"
            say "or run it directly: $bindir/automaton"
            ;;
    esac
}

main "$@"
