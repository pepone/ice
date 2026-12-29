#!/bin/sh
# Uses Ice for Python from this source tree and grpcio from PyPI. PYTHON must be the version Ice was built for.
set -e
cd "$(dirname "$0")"
PYTHON=${PYTHON:-python3}
[ -d build/venv ] || $PYTHON -m venv --system-site-packages build/venv
build/venv/bin/pip install -q grpcio==1.86.1 grpcio-tools==1.86.1
mkdir -p generated
../../cpp/bin/slice2py --output-dir generated ../slice/Perf.ice
build/venv/bin/python -m grpc_tools.protoc -I ../proto --python_out=generated --grpc_python_out=generated \
    ../proto/perf.proto
