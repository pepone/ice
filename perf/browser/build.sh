#!/bin/sh
# Needs the .NET 10 SDK, Node.js, Playwright with its Chromium, certutil (libnss3-tools), and perf/js and perf/csharp
# built. Linux x86_64 only for now.
set -e
cd "$(dirname "$0")"
DOTNET=${DOTNET_ROOT:+$DOTNET_ROOT/}dotnet
mkdir -p build/generated build/tools build/www
npm install --no-audit --no-fund

# The official releases of the generators, and protoc from the Grpc.Tools package.
[ -x build/tools/protoc-gen-grpc-web ] || {
    curl -fsSL -o build/tools/protoc-gen-grpc-web \
        https://github.com/grpc/grpc-web/releases/download/2.1.1/protoc-gen-grpc-web-2.1.1-linux-x86_64
    chmod +x build/tools/protoc-gen-grpc-web
}
[ -x build/tools/bin/protoc-gen-js ] || {
    curl -fsSL -o build/tools/js.tar.gz \
        https://github.com/protocolbuffers/protobuf-javascript/releases/download/v4.0.3/protobuf-javascript-4.0.3-linux-x86_64.tar.gz
    tar -xzf build/tools/js.tar.gz -C build/tools
}

../../cpp/bin/slice2cs --output-dir build/generated ../slice/Perf.ice
../../cpp/bin/slice2js --output-dir build/generated ../slice/Perf.ice
sed 's/"ssl" : "tcp"/"wss" : "ws"/' ../csharp/ice_server/Program.cs > build/generated/IceServer.cs
for p in ice_server grpc_server; do
    "$DOTNET" build -v:q -nologo -nodeReuse:false -p:UseSharedCompilation=false $p/$p.csproj
done

PROTOC=$(ls "${NUGET_PACKAGES:-$HOME/.nuget/packages}"/grpc.tools/2.86.0/tools/linux_x64/protoc)
chmod +x "$PROTOC"
"$PROTOC" -I ../proto --plugin=build/tools/protoc-gen-grpc-web --plugin=build/tools/bin/protoc-gen-js \
    --js_out=import_style=commonjs,binary:build/generated \
    --grpc-web_out=import_style=commonjs,mode=grpcweb:build/generated perf.proto
# This package is a module package, so CommonJS files need the .cjs extension.
mv build/generated/perf_pb.js build/generated/perf_pb.cjs
sed "s/perf_pb.js/perf_pb.cjs/" build/generated/perf_grpc_web_pb.js > build/generated/perf_grpc_web_pb.cjs
for f in ice grpc fetch; do
    npx esbuild ${f}_client.js --bundle --minify --platform=browser --format=esm --define:global=globalThis \
        --outfile=build/www/$f.js --log-level=warning
    echo "<!doctype html><meta charset=utf-8><title>$f</title><script type=module src=/$f.js></script>" > build/www/$f.html
done
ls -l build/www
