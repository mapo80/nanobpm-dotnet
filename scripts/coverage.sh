#!/usr/bin/env bash
# coverage.sh — Run the NanoBpm.DotNet unit tests with coverage and enforce the threshold.
#
# Usage:
#   ./scripts/coverage.sh
#
# Environment:
#   DOTNET        .NET SDK 11 executable, with the .NET 10 runtime as well: the tests run on
#                 net10.0 and net11.0 (default: a `dotnet` with SDK 11, found automatically)
#   MIN_LINE      minimum line coverage of the NanoBpm.DotNet assembly, percent (default 90)
#   MIN_BRANCH    minimum branch coverage, percent (default 0 = report only)
#   CONFIGURATION build configuration (default Debug)
#
# Produces (git-ignored):
#   coverage/raw/**/coverage.cobertura.xml   one report per test run (coverlet)
#   coverage/report/Cobertura.xml            merged report (ReportGenerator)
#   coverage/report/Summary.txt              text summary
#   coverage/report/index.html               HTML report
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
DOTNET_DIR="$ROOT_DIR/dotnet"
COVERAGE_DIR="$ROOT_DIR/coverage"
MIN_LINE="${MIN_LINE:-90}"
MIN_BRANCH="${MIN_BRANCH:-0}"
CONFIGURATION="${CONFIGURATION:-Debug}"

# A dotnet with SDK 11: $DOTNET, then `dotnet` on PATH, then the usual install locations.
find_dotnet() {
    local candidates=()
    [ -n "${DOTNET:-}" ] && candidates+=("$DOTNET")
    command -v dotnet >/dev/null 2>&1 && candidates+=("$(command -v dotnet)")
    candidates+=("/opt/homebrew/bin/dotnet" "/usr/local/share/dotnet/dotnet" "/usr/share/dotnet/dotnet" "$HOME/.dotnet/dotnet")
    for c in "${candidates[@]}"; do
        if [ -x "$c" ] && "$c" --list-sdks 2>/dev/null | grep -q '^11\.'; then
            echo "$c"
            return 0
        fi
    done
    echo "Error: no .NET SDK 11 found (set DOTNET=/path/to/dotnet)" >&2
    return 1
}
DOTNET="$(find_dotnet)"
echo "Using $DOTNET ($("$DOTNET" --version))"

rm -rf "$COVERAGE_DIR/raw" "$COVERAGE_DIR/report"
mkdir -p "$COVERAGE_DIR"

cd "$DOTNET_DIR"
"$DOTNET" tool restore >/dev/null

echo "=== Unit tests with coverage ==="
"$DOTNET" test NanoBpm.DotNet.Tests/NanoBpm.DotNet.Tests.csproj \
    -c "$CONFIGURATION" \
    --collect "XPlat Code Coverage" \
    --settings coverage.runsettings \
    --results-directory "$COVERAGE_DIR/raw"

echo ""
echo "=== Merging reports ==="
"$DOTNET" tool run reportgenerator \
    "-reports:$COVERAGE_DIR/raw/**/coverage.cobertura.xml" \
    "-targetdir:$COVERAGE_DIR/report" \
    "-reporttypes:Cobertura;TextSummary;Html" \
    "-assemblyfilters:+NanoBpm.DotNet" \
    "-verbosity:Warning"

SUMMARY="$COVERAGE_DIR/report/Summary.txt"
echo ""
cat "$SUMMARY"
echo ""

# "  Line coverage: 93.4%" / "  Branch coverage: 88.1% (…)"
percent() { grep -m1 "$1" "$SUMMARY" | sed -E 's/.*: *([0-9.]+)%.*/\1/'; }
LINE="$(percent 'Line coverage:')"
BRANCH="$(percent 'Branch coverage:')"
if [ -z "$LINE" ]; then
    echo "Error: could not read the line coverage from $SUMMARY" >&2
    exit 1
fi

echo "NanoBpm.DotNet line coverage:   ${LINE}% (minimum ${MIN_LINE}%)"
echo "NanoBpm.DotNet branch coverage: ${BRANCH:-n/a}% (minimum ${MIN_BRANCH}%)"
echo "HTML report: $COVERAGE_DIR/report/index.html"

below() { awk -v a="$1" -v b="$2" 'BEGIN { exit !(a + 0 < b + 0) }'; }
if below "$LINE" "$MIN_LINE"; then
    echo "FAILED: line coverage ${LINE}% is below ${MIN_LINE}%" >&2
    exit 1
fi
if [ -n "$BRANCH" ] && below "$BRANCH" "$MIN_BRANCH"; then
    echo "FAILED: branch coverage ${BRANCH}% is below ${MIN_BRANCH}%" >&2
    exit 1
fi
echo "OK: coverage thresholds met"
