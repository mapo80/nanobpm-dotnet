#!/usr/bin/env bash
# test-integration.sh: runs the NanoBpm.DotNet integration tests (the seven use cases of
# docs/use-cases.md plus durability, crash recovery, projection, concurrency and throughput)
# against the real native worker.
#
# Usage:
#   scripts/test-integration.sh                 # every integration test
#   scripts/test-integration.sh --skip-throughput
#                                               # leave out the throughput smoke test (Category=Throughput)
#   scripts/test-integration.sh -- <args>       # extra arguments for `dotnet test` (e.g. --filter ...)
#
# The worker is taken from output/<host-rid>/bin/ and built there with scripts/build-native.sh
# (release, takes several minutes) when it is missing. NANOBPM_WORKER_PATH, when set, points the
# tests at another worker binary and skips the build.
#
# Each scenario writes its trace to artifacts/traces/<useCase>-<scenario>.json; render them with
#   cd tools/diagrams && npm ci && npm run render:all
#
# Environment:
#   DOTNET          .NET SDK 11 executable with the .NET 10 runtime as well, since the tests run on
#                   net10.0 and net11.0 (default: `dotnet` on PATH). When another dotnet comes
#                   first on PATH: DOTNET=$HOME/.dotnet/dotnet
#   CONFIGURATION   build configuration (default Debug)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
CONFIGURATION="${CONFIGURATION:-Debug}"
PROJECT="$ROOT_DIR/dotnet/NanoBpm.DotNet.IntegrationTests/NanoBpm.DotNet.IntegrationTests.csproj"

FILTER=()
EXTRA=()
while [ $# -gt 0 ]; do
    case "$1" in
        --skip-throughput) FILTER=(--filter "Category!=Throughput"); shift ;;
        --) shift; EXTRA=("$@"); break ;;
        -h|--help) sed -n '2,23p' "$0"; exit 0 ;;
        *) echo "Unknown argument: $1 (see --help)" >&2; exit 2 ;;
    esac
done

if ! command -v "$DOTNET" >/dev/null 2>&1; then
    echo "Error: '$DOTNET' not found; set DOTNET=/path/to/dotnet (SDK 11)" >&2
    exit 1
fi
echo "Using $DOTNET ($("$DOTNET" --version))"

if [ -n "${NANOBPM_WORKER_PATH:-}" ]; then
    echo "Worker: $NANOBPM_WORKER_PATH (NANOBPM_WORKER_PATH)"
else
    RID="$("$SCRIPT_DIR/build-native.sh" --print-rid)"
    WORKER="$ROOT_DIR/output/$RID/bin/nanobpm_worker"
    [ "${RID#win-}" != "$RID" ] && WORKER="$WORKER.exe"
    if [ ! -x "$WORKER" ]; then
        echo "No worker at $WORKER: building it (release, this takes a while)..."
        "$SCRIPT_DIR/build-native.sh"
    fi
    echo "Worker: $WORKER"
fi

echo ""
echo "=== Integration tests ==="
"$DOTNET" test "$PROJECT" -c "$CONFIGURATION" --logger "console;verbosity=normal" \
    ${FILTER[@]+"${FILTER[@]}"} ${EXTRA[@]+"${EXTRA[@]}"}

echo ""
echo "Traces: $ROOT_DIR/artifacts/traces (render: cd tools/diagrams && npm run render:all)"
