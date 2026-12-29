#!/bin/sh
# Builds Ice for Python in this source tree for PYTHON (default: python3), which needs its development files, and installs
# grpcio from PyPI. Build cpp first.
set -e
cd "$(dirname "$0")"
PYTHON=${PYTHON:-python3}
[ -d build/venv ] || $PYTHON -m venv --system-site-packages build/venv
build/venv/bin/pip install -q grpcio==1.86.1 grpcio-tools==1.86.1
make -C ../../python PYTHON="$(command -v "$PYTHON")" srcs
mkdir -p generated
../../cpp/bin/slice2py --output-dir generated ../slice/Perf.ice
build/venv/bin/python -m grpc_tools.protoc -I ../proto --python_out=generated --grpc_python_out=generated \
    ../proto/perf.proto
