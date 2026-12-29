#!/bin/sh
# Copyright (c) ZeroC, Inc.
#
# Builds what is needed and runs the whole comparison on this machine: perf/run.sh [language...]
# Without arguments: every language in languages.json. A language that can't be built here is skipped and named at the end.
# BUILD_ONLY=1 stops before the comparison.
# gRPC comes from conda-forge into perf/.grpc unless GRPC_HOME names a prefix. Results go to perf/results/local/.
set -e
PERF=$(cd "$(dirname "$0")" && pwd)
ICE=$(dirname "$PERF")
JOBS=$(getconf _NPROCESSORS_ONLN)
MICROMAMBA_VERSION=2.10.0-1
[ $# -gt 0 ] || set -- $(python3 -c 'import json, sys; print(*json.load(open(sys.argv[1])))' "$PERF/languages.json")

if [ -z "$GRPC_HOME" ]; then
    GRPC_HOME=$PERF/.grpc
    if [ ! -d "$GRPC_HOME/lib" ]; then
        case $(uname -s)-$(uname -m) in
            Linux-x86_64) platform=linux-64 ;;
            Linux-aarch64) platform=linux-aarch64 ;;
            Darwin-arm64) platform=osx-arm64 ;;
            *) echo "no gRPC package for this platform: set GRPC_HOME" >&2; exit 1 ;;
        esac
        mkdir -p "$PERF/.mamba"
        curl -fsSL "https://conda.anaconda.org/conda-forge/$platform/micromamba-$MICROMAMBA_VERSION.tar.bz2" |
            tar -xjf - -C "$PERF/.mamba" bin/micromamba
        "$PERF/.mamba/bin/micromamba" create -y -q -r "$PERF/.mamba" -p "$GRPC_HOME" -c conda-forge \
            libgrpc=1.86.1
    fi
fi
export GRPC_HOME

if [ "$(uname -s)" = Darwin ]; then
    # Ice for C++ needs both.
    for formula in mcpp lmdb; do
        [ -d "$(brew --prefix)/opt/$formula" ] || brew install "$formula"
    done
fi
make -C "$ICE/cpp" -j"$JOBS" OPTIMIZE=yes srcs
built=
skipped=
# The JavaScript, PHP and Ruby clients call the C++ servers.
"$PERF/cpp/build.sh"
for language in "$@"; do
    if [ "$language" = cpp ] || "$PERF/$language/build.sh"; then
        built="$built $language"
    else
        skipped="$skipped $language"
    fi
done
if [ -n "$BUILD_ONLY" ]; then
    echo "Built:$built. Not built:$skipped"
    exit 0
fi
out=$PERF/results/local/$(uname -s)-$(uname -m)-$(date -u +%Y%m%dT%H%M%SZ).json
status=0
[ -z "$built" ] || "$PERF/bench.py" $built --out "$out" || status=$?
[ -z "$skipped" ] || echo "Not built on this machine:$skipped"
echo "Results: $out"
exit $status
