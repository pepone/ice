#!/bin/sh
# ICE_HOME: an Ice source tree with C++ built, or an install prefix. GRPC_HOME: a prefix with gRPC and protobuf; the
# default is the one that run.sh installs, then Homebrew's on macOS, or /opt/grpc.
# BENCH_ICE_ONLY=1 skips the gRPC programs.
set -e
cd "$(dirname "$0")"
ICE_HOME=${ICE_HOME:-$(cd ../.. && pwd)}
if [ -z "$GRPC_HOME" ]; then
    GRPC_HOME=/opt/grpc
    if [ -d ../.grpc/lib ]; then
        GRPC_HOME=$(cd ../.grpc && pwd)
    elif command -v brew > /dev/null; then
        GRPC_HOME=$(brew --prefix)
    fi
fi
CXX=${CXX:-c++}
[ -d "$ICE_HOME/cpp" ] && ICE_CPP=$ICE_HOME/cpp || ICE_CPP=$ICE_HOME
for d in lib/x86_64-linux-gnu lib/aarch64-linux-gnu lib64 lib; do
    if [ -e "$ICE_CPP/$d/libIce.so" ] || [ -e "$ICE_CPP/$d/libIce.dylib" ]; then
        ICE_LIB=$ICE_CPP/$d
        break
    fi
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
# Not pkg-config: it takes minutes to walk the dependencies of Abseil, and conda's package for macOS lacks zlib.pc.
GRPC_FLAGS="-std=c++20 -O2 -DNDEBUG -DPROTOBUF_USE_DLLS -pthread -I build -I $GRPC_HOME/include"
GRPC_LIBS="-lgrpc++ -lgrpc -lgpr -lprotobuf"
for lib in "$GRPC_HOME"/lib/libabsl_*; do
    name=$(basename "$lib")
    case $name in
        *.*.*) ;; # a versioned name of the same library
        *.so | *.dylib) name=${name%.*}; GRPC_LIBS="$GRPC_LIBS -l${name#lib}" ;;
    esac
done
[ "$(uname)" = Darwin ] && USED_ONLY=-Wl,-dead_strip_dylibs || USED_ONLY=-Wl,--as-needed
$CXX $GRPC_FLAGS -c build/perf.pb.cc -o build/pb.o &
$CXX $GRPC_FLAGS -c build/perf.grpc.pb.cc -o build/grpcpb.o &
wait
for f in server client; do
    $CXX $GRPC_FLAGS grpc_$f.cpp build/pb.o build/grpcpb.o -o build/grpc_$f \
        -L "$GRPC_HOME/lib" -Wl,-rpath,"$GRPC_HOME/lib" $USED_ONLY $GRPC_LIBS &
done
wait
ls build/ice_server build/ice_client build/grpc_server build/grpc_client
