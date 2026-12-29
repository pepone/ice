#!/bin/sh
# Uses Ice for JavaScript from this source tree and grpc-js from npm. Build cpp first: both clients call C++ servers.
set -e
cd "$(dirname "$0")"
CXX=${CXX:-g++}
ICE_CPP=${ICE_HOME:-$(cd ../.. && pwd)}/cpp
for d in lib/x86_64-linux-gnu lib/aarch64-linux-gnu lib64 lib; do
    [ -e "$ICE_CPP/$d/libIce.so" ] && ICE_LIB=$ICE_CPP/$d && break
done
mkdir -p build generated
# The runtime itself is generated from Slice files by the js build; only do it when it is missing.
[ -f ../../js/packages/ice/src/Ice/OperationMode.js ] || (cd ../../js && npm install && npx gulp dist)
npm install --no-audit --no-fund
"$ICE_CPP/bin/slice2js" --output-dir generated ../slice/Perf.ice
npx pbjs -t static-module -w commonjs --no-create=false -o generated/perf_pb.cjs ../proto/perf.proto
# Ice for JavaScript does TLS over WebSocket only: the same C++ server, with a wss endpoint in place of ssl.
sed 's/"ssl" : "tcp"/"wss" : "tcp"/' ../cpp/ice_server.cpp > build/ice_server.cpp
$CXX -std=c++20 -O2 -DNDEBUG -pthread -I ../cpp -I ../cpp/build -I "$ICE_CPP/include" -I "$ICE_CPP/include/generated" \
    build/ice_server.cpp ../cpp/build/Perf.cpp -o build/ice_server -L "$ICE_LIB" -Wl,-rpath,"$ICE_LIB" -lIce
