#!/bin/sh
# Uses Ice for Ruby from this source tree and the precompiled grpc gem from rubygems.org. RUBY must be the version Ice
# was built for: 3.4 or higher. Build cpp first: both clients call C++ servers.
set -e
cd "$(dirname "$0")"
ICE_HOME=${ICE_HOME:-$(cd ../.. && pwd)}
RUBY=${RUBY:-ruby}
mkdir -p build/bin generated
ln -sf "$(command -v "$RUBY")" build/bin/ruby
[ -e "$ICE_HOME/ruby/ruby/IceRuby.so" ] || make -C "$ICE_HOME/ruby" RUBY="$(command -v "$RUBY")" srcs
"$RUBY" -S gem install --silent --no-document --install-dir build/gems grpc:1.86.0 grpc-tools:1.86.0
"$ICE_HOME/cpp/bin/slice2rb" --output-dir generated ../slice/Perf.ice
GEM_PATH="$PWD/build/gems" "$RUBY" build/gems/bin/grpc_tools_ruby_protoc -I ../proto --ruby_out=generated \
    --grpc_out=generated ../proto/perf.proto
"$RUBY" -v
ls -d build/gems/gems/*
