#!/bin/sh
# Needs PHP 8.1 or higher with its development files (phpize), Composer, Ice for PHP from this source tree, and gRPC and
# protobuf in GRPC_HOME. gRPC recommends the native protobuf extension; both native extensions are built here, from the
# released sources, with the flags PECL uses. Build cpp first: both clients call C++ servers.
set -e
cd "$(dirname "$0")"
ICE_HOME=${ICE_HOME:-$(cd ../.. && pwd)}
GRPC_HOME=${GRPC_HOME:-/opt/grpc}
GRPC_VERSION=1.86.1
PROTOBUF_VERSION=35.1
mkdir -p build generated
[ -e "$ICE_HOME/php/lib/ice.so" ] || make -C "$ICE_HOME/php" srcs

if [ ! -e build/protobuf/modules/protobuf.so ]; then
    rm -rf build/protobuf build/protobuf-src
    mkdir -p build/protobuf-src
    curl -fsSL "https://codeload.github.com/protocolbuffers/protobuf/tar.gz/refs/tags/v$PROTOBUF_VERSION" |
        tar xz -C build/protobuf-src --strip-components=1
    cp -r build/protobuf-src/php/ext/google/protobuf build/protobuf
    mkdir -p build/protobuf/third_party
    cp -r build/protobuf-src/third_party/utf8_range build/protobuf/third_party/
    (cd build/protobuf && phpize && ./configure --enable-protobuf && make -j4)
fi
if [ ! -e build/grpc/modules/grpc.so ]; then
    rm -rf build/grpc build/grpc-src
    mkdir -p build/grpc-src
    curl -fsSL "https://codeload.github.com/grpc/grpc/tar.gz/refs/tags/v$GRPC_VERSION" |
        tar xz -C build/grpc-src --strip-components=1
    cp -r build/grpc-src/src/php/ext/grpc build/grpc
    (cd build/grpc && phpize && LDFLAGS="-Wl,-rpath,$GRPC_HOME/lib" ./configure --enable-grpc="$GRPC_HOME" && make -j4)
fi
# libgrpc needs at least the OpenSSL it was built with, and PHP itself may link with an older one of the same major
# version. languages.json puts this directory first in the library path of the gRPC client.
mkdir -p build/openssl
ln -sf "$GRPC_HOME"/lib/libssl.so.3 "$GRPC_HOME"/lib/libcrypto.so.3 build/openssl/
composer install --no-interaction --quiet --optimize-autoloader
"$ICE_HOME/cpp/bin/slice2php" --output-dir generated ../slice/Perf.ice
"$GRPC_HOME/bin/protoc" -I ../proto --php_out=generated --grpc_out=generated \
    --plugin=protoc-gen-grpc="$GRPC_HOME/bin/grpc_php_plugin" ../proto/perf.proto
composer dump-autoload --quiet --optimize
ls build/protobuf/modules/protobuf.so build/grpc/modules/grpc.so "$ICE_HOME/php/lib/ice.so"
