#!/bin/sh
# Needs the .NET 10 SDK (dotnet on PATH, or DOTNET_ROOT) and slice2cs from this source tree's C++ build. gRPC and
# protobuf come from NuGet. SLICE2CS: the path of slice2cs, when it's not in cpp/bin (for example on Windows).
set -e
cd "$(dirname "$0")"
DOTNET=${DOTNET_ROOT:+$DOTNET_ROOT/}dotnet
mkdir -p build/slice
"${SLICE2CS:-../../cpp/bin/slice2cs}" --output-dir build/slice ../slice/Perf.ice
# Ice's projects load this task to run slice2cs, and don't build it.
"$DOTNET" build -c Release -v:q -nologo -nodeReuse:false -p:UseSharedCompilation=false \
    ../../csharp/src/ZeroC.Ice.Slice.Tools/ZeroC.Ice.Slice.Tools.csproj
for p in ice_server ice_client grpc_server grpc_client; do
    "$DOTNET" build -v:q -nologo -nodeReuse:false -p:UseSharedCompilation=false $p/$p.csproj
done
ls build/ice_server/ice_server* build/ice_client/ice_client* build/grpc_server/grpc_server* build/grpc_client/grpc_client* >/dev/null
