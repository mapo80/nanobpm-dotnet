#!/usr/bin/env bash
# build-native.sh: builds the nanobpm_worker native worker (native/) in release
# mode and assembles it, with its license files, under output/<rid>/.
#
# Usage:
#   scripts/build-native.sh                     # build for the host
#   scripts/build-native.sh --target <triple>   # build for a Rust target triple
#   scripts/build-native.sh --print-rid [--target <triple>]
#                                               # print the .NET RID and exit
#
# Output:
#   output/<rid>/bin/nanobpm_worker[.exe]
#   output/<rid>/licenses/nano-bpm/{LICENSE,NOTICE}
#   output/<rid>/licenses/THIRD-PARTY.txt
#   output/<rid>/licenses/third-party/<crate>-<version>/...
#
# Environment:
#   OUTPUT_DIR   artifact root (default: <repo>/output)
#   CARGO        cargo executable (default: cargo)
#   CARGO_TARGET_DIR  cargo build directory (default: native/target)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
NATIVE_DIR="$REPO_DIR/native"
OUTPUT_ROOT="${OUTPUT_DIR:-$REPO_DIR/output}"
CARGO="${CARGO:-cargo}"
ENGINE_REVISION="$(tr -d '[:space:]' < "$REPO_DIR/NANOBPM_VERSION")"

usage() {
    sed -n '2,20p' "$0" | sed 's/^# \{0,1\}//'
}

TARGET=""
PRINT_RID=0
while [ $# -gt 0 ]; do
    case "$1" in
        --target)
            [ $# -ge 2 ] || { echo "ERROR: --target needs a value" >&2; exit 1; }
            TARGET="$2"
            shift 2
            ;;
        --target=*)
            TARGET="${1#--target=}"
            shift
            ;;
        --print-rid)
            PRINT_RID=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "ERROR: unknown argument '$1'" >&2
            usage >&2
            exit 1
            ;;
    esac
done

host_triple() {
    rustc -vV | sed -n 's/^host: //p'
}

# Maps a Rust target triple to a .NET runtime identifier.
rid_for() {
    case "$1" in
        aarch64-apple-darwin)                               echo "osx-arm64" ;;
        x86_64-apple-darwin)                                echo "osx-x64" ;;
        x86_64-unknown-linux-gnu|x86_64-unknown-linux-musl) echo "linux-x64" ;;
        aarch64-unknown-linux-gnu|aarch64-unknown-linux-musl) echo "linux-arm64" ;;
        x86_64-pc-windows-msvc|x86_64-pc-windows-gnu)       echo "win-x64" ;;
        aarch64-pc-windows-msvc|aarch64-pc-windows-gnullvm) echo "win-arm64" ;;
        *) return 1 ;;
    esac
}

EFFECTIVE_TARGET="${TARGET:-$(host_triple)}"
if ! RID="$(rid_for "$EFFECTIVE_TARGET")"; then
    echo "ERROR: no .NET RID for target '$EFFECTIVE_TARGET'" >&2
    exit 1
fi

if [ "$PRINT_RID" = "1" ]; then
    echo "$RID"
    exit 0
fi

case "$EFFECTIVE_TARGET" in
    *-windows-*) EXE=".exe" ;;
    *)           EXE="" ;;
esac

echo "============================================"
echo " nanobpm_worker build"
echo " Target:  $EFFECTIVE_TARGET ($RID)"
echo " Engine:  nano-bpm $ENGINE_REVISION"
echo " Rust:    $(rustc --version)"
echo " Output:  $OUTPUT_ROOT/$RID"
echo "============================================"

LOCKED=()
[ -f "$NATIVE_DIR/Cargo.lock" ] && LOCKED=(--locked)

echo ">>> Building (release)..."
BUILD_ARGS=(build --release --manifest-path "$NATIVE_DIR/Cargo.toml" --bin nanobpm_worker)
[ ${#LOCKED[@]} -gt 0 ] && BUILD_ARGS+=("${LOCKED[@]}")
[ -n "$TARGET" ] && BUILD_ARGS+=(--target "$TARGET")
"$CARGO" "${BUILD_ARGS[@]}"

TARGET_DIR="${CARGO_TARGET_DIR:-$NATIVE_DIR/target}"
if [ -n "$TARGET" ]; then
    BUILT="$TARGET_DIR/$TARGET/release/nanobpm_worker$EXE"
else
    BUILT="$TARGET_DIR/release/nanobpm_worker$EXE"
fi
[ -f "$BUILT" ] || { echo "ERROR: $BUILT was not produced" >&2; exit 1; }

echo ">>> Assembling $OUTPUT_ROOT/$RID..."
OUT="$OUTPUT_ROOT/$RID"
rm -rf "$OUT"
mkdir -p "$OUT/bin" "$OUT/licenses/nano-bpm"
cp "$BUILT" "$OUT/bin/nanobpm_worker$EXE"
chmod +x "$OUT/bin/nanobpm_worker$EXE"

# nano-bpm engine-core is Apache-2.0; its repository ships no license file, so
# the Apache-2.0 text comes from this repository (same license) and the attribution is written here.
cp "$REPO_DIR/LICENSE" "$OUT/licenses/nano-bpm/LICENSE"
cat > "$OUT/licenses/nano-bpm/NOTICE" <<NOTICE
nanobpm_worker embeds nano-bpm engine-core (crate nanobpmn-engine-core),
https://github.com/nanobpm/nano-bpm, revision $ENGINE_REVISION,
licensed under the Apache License, Version 2.0 (see LICENSE in this folder).

The engine is used unmodified as a library dependency.
NOTICE

# The inventory of every other crate, generated from cargo metadata.
METADATA_ARGS=(metadata --format-version 1 --manifest-path "$NATIVE_DIR/Cargo.toml" --filter-platform "$EFFECTIVE_TARGET")
[ ${#LOCKED[@]} -gt 0 ] && METADATA_ARGS+=("${LOCKED[@]}")
# license-inventory is a tiny separate package (serde_json only): it builds in
# seconds for the host, whatever the worker's target.
INVENTORY_ARGS=(run --quiet --release --manifest-path "$NATIVE_DIR/license-inventory/Cargo.toml")
[ -f "$NATIVE_DIR/license-inventory/Cargo.lock" ] && INVENTORY_ARGS+=(--locked)
"$CARGO" "${METADATA_ARGS[@]}" | "$CARGO" "${INVENTORY_ARGS[@]}" -- "$OUT/licenses"

if [ -z "$TARGET" ] || [ "$EFFECTIVE_TARGET" = "$(host_triple)" ]; then
    echo ">>> Smoke test: $("$OUT/bin/nanobpm_worker$EXE" --version)"
fi

SIZE_BYTES="$(wc -c < "$OUT/bin/nanobpm_worker$EXE" | tr -d '[:space:]')"
echo ""
echo "Built $OUT/bin/nanobpm_worker$EXE ($SIZE_BYTES bytes)"
