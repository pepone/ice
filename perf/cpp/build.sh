#!/bin/sh
# ICE_HOME: an Ice source tree with C++ built, or an install prefix. GRPC_HOME: a prefix with gRPC and protobuf.
# BENCH_ICE_ONLY=1 skips the gRPC programs.
set -e
cd "$(dirname "$0")"
ICE_HOME=${ICE_HOME:-$(cd ../.. && pwd)}
GRPC_HOME=${GRPC_HOME:-/opt/grpc}
CXX=${CXX:-g++}
[ -d "$ICE_HOME/cpp" ] && ICE_CPP=$ICE_HOME/cpp || ICE_CPP=$ICE_HOME
for d in lib/x86_64-linux-gnu lib/aarch64-linux-gnu lib64 lib; do
    [ -e "$ICE_CPP/$d/libIce.so" ] && ICE_LIB=$ICE_CPP/$d && break
done
mkdir -p build
"$ICE_CPP/bin/slice2cpp" --output-dir build ../slice/Perf.ice
ICE_FLAGS="-std=c++20 -O2 -DNDEBUG -pthread -I build -I $ICE_CPP/include -I $ICE_CPP/include/generated"
for f in server client; do
    $CXX $ICE_FLAGS ice_$f.cpp build/Perf.cpp -o build/ice_$f -L "$ICE_LIB" -Wl,-rpath,"$ICE_LIB" -lIce &
done
if [ -n "$BENCH_ICE_ONLY" ]; then
    wait
    ls build/ice_server build/ice_client
    exit 0
fi
"$GRPC_HOME/bin/protoc" -I ../proto --cpp_out=build --grpc_out=build \
    --plugin=protoc-gen-grpc="$GRPC_HOME/bin/grpc_cpp_plugin" ../proto/perf.proto
PKG="env PKG_CONFIG_PATH=$GRPC_HOME/lib/pkgconfig:$GRPC_HOME/share/pkgconfig pkg-config"
$CXX -std=c++20 -O2 -DNDEBUG -I build $($PKG --cflags grpc++ protobuf) -c build/perf.pb.cc -o build/pb.o &
$CXX -std=c++20 -O2 -DNDEBUG -I build $($PKG --cflags grpc++ protobuf) -c build/perf.grpc.pb.cc -o build/grpcpb.o &
wait
for f in server client; do
    $CXX -std=c++20 -O2 -DNDEBUG -pthread -I build $($PKG --cflags grpc++ protobuf) grpc_$f.cpp build/pb.o \
        build/grpcpb.o -o build/grpc_$f -Wl,-rpath,"$GRPC_HOME/lib" $($PKG --libs grpc++ protobuf) &
done
wait
ls build/ice_server build/ice_client build/grpc_server build/grpc_client
