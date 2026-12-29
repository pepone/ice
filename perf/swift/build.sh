#!/bin/sh
# Needs Swift 6.1 or later; on macOS, Xcode 16.3 or later. Ice for Swift runs on macOS and iOS only, so its programs are
# built on macOS only, after Ice for C++ when that isn't built yet, which needs Homebrew.
# PROTOC_PATH: a protoc to use rather than building it from source; the default is the one in GRPC_HOME, if any.
set -e
cd "$(dirname "$0")"
[ -n "$PROTOC_PATH" ] || [ ! -x "$GRPC_HOME/bin/protoc" ] || export PROTOC_PATH="$GRPC_HOME/bin/protoc"
swift build -c release --package-path grpc
if [ "$(uname)" = Darwin ]; then
    if [ ! -d ../../cpp/lib/XCFrameworks/Ice.xcframework ] || [ ! -f ../../cpp/bin/slice2swift.artifactbundle.zip ]; then
        for formula in mcpp lmdb; do
            [ -d "$(brew --prefix)/opt/$formula" ] || brew install "$formula"
        done
        make -C ../../cpp -j"$(getconf _NPROCESSORS_ONLN)" OPTIMIZE=yes srcs
    fi
    swift build -c release --package-path ice
fi
