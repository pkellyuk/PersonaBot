#!/bin/sh
# Automaton CLI installer for Linux x64.
#
#   curl -fsSL https://automaton.design/install.sh | sh
#
# Installs the self-contained CLI (no .NET needed) for the current user:
#   ~/.local/share/automaton-cli/builds/<build>   one folder per build
#   ~/.local/share/automaton-cli/current          symlink to the active build
#   ~/.local/bin/automaton                        symlink to current/automaton
# A build is named by its commit and commit date, e.g. a8df8d3-2026-11-05;
# Automaton has no version numbers. Running this again updates to the latest
# release; builds sit side by side, so a CLI that is already running keeps
# working while the link moves.
#
# Optional environment:
#   AUTOMATON_BUILD          install this build (e.g. a8df8d3-2026-11-05) instead of the latest
#   AUTOMATON_INSTALL_DIR    where builds live (default ~/.local/share/automaton-cli)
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

# "automaton --version" prints exactly one line: "Automaton CLI <build>".
is_build() {
    [ "$(printf '%s\n' "$1" | head -n 1)" = "Automaton CLI $2" ]
}

main() {
    base="${AUTOMATON_DOWNLOAD_BASE:-https://automaton.design}"
    base="${base%/}"
    root="${AUTOMATON_INSTALL_DIR:-$HOME/.local/share/automaton-cli}"
    bindir="${AUTOMATON_BIN_DIR:-$HOME/.local/bin}"
    build="${AUTOMATON_BUILD:-}"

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

    if [ -z "$build" ]; then
        say "finding the latest release"
        pointer="$(fetch "$base/cli/$rid/latest.txt")" || fail "could not read $base/cli/$rid/latest.txt"
        # One line: build file sha256 bytes
        set -- $pointer
        [ "$#" -ge 3 ] || fail "the release pointer was not understood: $pointer"
        build="$1"
        file="$2"
        expected="$3"
    else
        file="automaton-cli-$build-$rid.tar.gz"
        sums="$(fetch "$base/cli/$build/$file.sha256")" || fail "build $build was not found on $base"
        set -- $sums
        expected="$1"
    fi
    case "$build" in
        *[!0-9A-Za-z.-]*|''|.*) fail "unexpected build text: $build" ;;
    esac
    case "$file" in
        */*|*..*) fail "unexpected archive name: $file" ;;
    esac
    expected="$(printf '%s' "$expected" | tr 'A-F' 'a-f')"
    say "build $build ($rid)"

    target="$root/builds/$build"
    if [ -x "$target/automaton" ] && is_build "$("$target/automaton" --version 2>/dev/null)" "$build"; then
        say "build $build is already installed; making it active"
    else
        work="$(mktemp -d "${TMPDIR:-/tmp}/automaton-install.XXXXXX")"
        # Removed however main() ends; the trap holds the literal path.
        trap "rm -rf '$work'" EXIT INT TERM

        say "downloading $file"
        fetch_to "$base/cli/$build/$file" "$work/$file" || fail "download failed: $base/cli/$build/$file"
        actual="$(sha256_of "$work/$file")"
        [ "$actual" = "$expected" ] || fail "checksum mismatch for $file (expected $expected, got $actual); nothing was installed"
        say "checksum verified"

        mkdir -p "$root/builds"
        stage="$root/builds/.stage-$$"
        rm -rf "$stage"
        mkdir -p "$stage"
        tar -xzf "$work/$file" -C "$stage" || { rm -rf "$stage"; fail "could not unpack $file"; }

        # The CLI must start before it replaces anything. --version reads no profile.
        if ! check="$("$stage/automaton" --version 2>&1)" || ! is_build "$check" "$build"; then
            rm -rf "$stage"
            case "$check" in
                *ICU*|*icu*) fail "the CLI needs the ICU library: install libicu (apt install libicu-dev, dnf install libicu) and run this again" ;;
            esac
            fail "the downloaded CLI did not start as build $build; nothing was installed. It printed: $check"
        fi

        rm -rf "$target"
        mv "$stage" "$target"
        say "unpacked to $target"
    fi

    # Swap the active build with one rename so nothing ever sees it half-made.
    # A "current" that is a real folder is a copy made by hand. Keep it, as the
    # build to roll back to, rather than linking inside it.
    if [ -d "$root/current" ] && [ ! -L "$root/current" ]; then
        kept="unmanaged-$(date +%Y%m%d%H%M%S)"
        mv "$root/current" "$root/builds/$kept"
        say "moved the existing hand-made install to $root/builds/$kept"
    fi

    # -T stops mv treating the old link as a directory to move into; where mv
    # lacks -T, ln -n replaces the old link in place instead.
    ln -sfn "builds/$build" "$root/current.new"
    if ! mv -Tf "$root/current.new" "$root/current" 2>/dev/null; then
        rm -f "$root/current.new"
        ln -sfn "builds/$build" "$root/current"
    fi

    # Installs from before builds were named by commit kept them in versions/.
    # Carry them over so the newest still counts as the one to roll back to. A
    # CLI running from one keeps working: Linux renames under open files.
    if [ -d "$root/versions" ]; then
        for dir in $(ls -1A "$root/versions" 2>/dev/null); do
            case "$dir" in
                .stage-*)
                    rm -rf "$root/versions/$dir"
                    continue
                    ;;
            esac
            if [ -e "$root/builds/$dir" ]; then
                say "dropped $root/versions/$dir: $root/builds/$dir already exists"
                rm -rf "$root/versions/$dir"
            else
                mv "$root/versions/$dir" "$root/builds/$dir"
                say "carried the earlier install $dir over to $root/builds/$dir"
            fi
        done
        rmdir "$root/versions" 2>/dev/null || say "left $root/versions in place: it is not empty"
    fi

    mkdir -p "$bindir"
    ln -sfn "$root/current/automaton" "$bindir/automaton"
    say "linked $bindir/automaton"

    # Keep the active build and the one before it, for a quick roll back.
    previous=""
    for dir in $(ls -1t "$root/builds" 2>/dev/null); do
        case "$dir" in .stage-*) continue ;; esac
        [ "$dir" = "$build" ] && continue
        if [ -z "$previous" ]; then
            previous="$dir"
            continue
        fi
        rm -rf "$root/builds/$dir"
        say "removed old build $dir"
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
