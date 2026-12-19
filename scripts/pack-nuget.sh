#!/usr/bin/env bash
# pack-nuget.sh — Build the NanoBpm.DotNet NuGet packages.
#
# Usage:
#   ./scripts/pack-nuget.sh                    # managed package + every NativeAssets package whose
#                                              # worker exists in output/<rid>/bin/
#   ./scripts/pack-nuget.sh macos              # managed package + NanoBpm.DotNet.NativeAssets.macOS
#   ./scripts/pack-nuget.sh linux windows      # several platforms
#   ./scripts/pack-nuget.sh managed            # only the managed package
#
# Native inputs: <OUTPUT_ROOT>/<rid>/bin/nanobpm_worker[.exe] and <OUTPUT_ROOT>/<rid>/licenses/,
# for rid in linux-x64 linux-arm64 osx-arm64 osx-x64 win-x64 win-arm64 (one or both
# architectures per platform). A platform named explicitly fails when none of its workers exist.
#
# Environment:
#   VERSION       package version override (e.g. VERSION=0.2.0)
#   OUTPUT_ROOT   folder holding the <rid>/ native outputs (default: $OUTPUT_DIR, then <repo>/output)
#   DOTNET        .NET SDK 10 executable (default: found automatically)
#
# Produces:
#   dotnet/nupkgs/NanoBpm.DotNet.<version>.nupkg (+ .snupkg when symbols are produced)
#   dotnet/nupkgs/NanoBpm.DotNet.NativeAssets.{Linux,macOS,Windows}.<version>.nupkg
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
NUPKG_DIR="$ROOT_DIR/dotnet/nupkgs"
OUTPUT_ROOT="${OUTPUT_ROOT:-${OUTPUT_DIR:-$ROOT_DIR/output}}"

# A dotnet with SDK 10: $DOTNET, then `dotnet` on PATH, then the usual install locations.
find_dotnet() {
    local candidates=()
    [ -n "${DOTNET:-}" ] && candidates+=("$DOTNET")
    command -v dotnet >/dev/null 2>&1 && candidates+=("$(command -v dotnet)")
    candidates+=("/opt/homebrew/bin/dotnet" "/usr/local/share/dotnet/dotnet" "/usr/share/dotnet/dotnet" "$HOME/.dotnet/dotnet")
    for c in "${candidates[@]}"; do
        if [ -x "$c" ] && "$c" --list-sdks 2>/dev/null | grep -q '^10\.'; then
            echo "$c"
            return 0
        fi
    done
    echo "Error: no .NET SDK 10 found (set DOTNET=/path/to/dotnet)" >&2
    return 1
}
DOTNET="$(find_dotnet)"

# platform → display name, first rid (x64 property), second rid (arm64 property), executable
platform_info() {
    case "$1" in
        linux)   echo "Linux linux-x64 linux-arm64 nanobpm_worker" ;;
        macos)   echo "macOS osx-x64 osx-arm64 nanobpm_worker" ;;
        windows) echo "Windows win-x64 win-arm64 nanobpm_worker.exe" ;;
        *) return 1 ;;
    esac
}

has_worker() { # platform → true when at least one of its workers exists
    read -r _ x64 arm64 exe <<<"$(platform_info "$1")"
    [ -f "$OUTPUT_ROOT/$x64/bin/$exe" ] || [ -f "$OUTPUT_ROOT/$arm64/bin/$exe" ]
}

# Which platforms to pack
PLATFORMS=()
if [ $# -eq 0 ]; then
    for p in linux macos windows; do
        has_worker "$p" && PLATFORMS+=("$p")
    done
    if [ ${#PLATFORMS[@]} -eq 0 ]; then
        echo "Error: no native worker found under $OUTPUT_ROOT/<rid>/bin/ (build the worker first," >&2
        echo "       or run '$0 managed' to pack only the managed package)." >&2
        exit 1
    fi
else
    for arg in "$@"; do
        case "$arg" in
            managed) ;;
            linux|macos|windows) PLATFORMS+=("$arg") ;;
            *) echo "Error: unknown platform '$arg' (expected linux, macos, windows or managed)" >&2; exit 1 ;;
        esac
    done
fi

# Resolve (and validate) every native input before packing anything.
# Unused architectures point at a folder that doesn't exist, so the defaults never leak in.
NONE="$ROOT_DIR/.no-native-dir/"
PLANS=()
for p in ${PLATFORMS[@]+"${PLATFORMS[@]}"}; do
    read -r display x64 arm64 exe <<<"$(platform_info "$p")"
    dir_x64="$NONE"; dir_arm64="$NONE"
    [ -f "$OUTPUT_ROOT/$x64/bin/$exe" ] && dir_x64="$OUTPUT_ROOT/$x64/"
    [ -f "$OUTPUT_ROOT/$arm64/bin/$exe" ] && dir_arm64="$OUTPUT_ROOT/$arm64/"
    if [ "$dir_x64" = "$NONE" ] && [ "$dir_arm64" = "$NONE" ]; then
        echo "Error: no $exe for $display in $OUTPUT_ROOT/$x64/bin/ or $OUTPUT_ROOT/$arm64/bin/" >&2
        exit 1
    fi
    PLANS+=("$display|$dir_x64|$dir_arm64")
done

mkdir -p "$NUPKG_DIR"
VERSION_ARGS=()
if [ -n "${VERSION:-}" ]; then
    VERSION_ARGS=(-p:Version="$VERSION")
    echo "Using version override: $VERSION"
fi

echo "=== Packing NanoBpm.DotNet (managed) ==="
"$DOTNET" pack "$ROOT_DIR/dotnet/NanoBpm.DotNet/NanoBpm.DotNet.csproj" \
    -c Release -o "$NUPKG_DIR" ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"}

for plan in ${PLANS[@]+"${PLANS[@]}"}; do
    IFS='|' read -r display dir_x64 dir_arm64 <<<"$plan"
    project="$ROOT_DIR/dotnet/NanoBpm.DotNet.NativeAssets.$display/NanoBpm.DotNet.NativeAssets.$display.csproj"
    echo ""
    echo "=== Packing NanoBpm.DotNet.NativeAssets.$display (x64: ${dir_x64/$NONE/none}, arm64: ${dir_arm64/$NONE/none}) ==="
    "$DOTNET" pack "$project" -c Release -o "$NUPKG_DIR" \
        -p:NativeDir_x64="$dir_x64" -p:NativeDir_arm64="$dir_arm64" \
        ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"}
done

echo ""
echo "=== Packages ==="
ls -la "$NUPKG_DIR"/*.nupkg
