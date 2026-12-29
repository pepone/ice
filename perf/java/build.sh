#!/bin/sh
# Needs a JDK (17 or higher) and Maven, which downloads gRPC and protoc. Build cpp first: this builds Ice for Java with it.
# ICE_HOME: an Ice source tree with Ice for C++ built. GRADLE_FLAGS: more options for Gradle.
set -e
cd "$(dirname "$0")"
ICE_HOME=${ICE_HOME:-$(cd ../.. && pwd)}
MVN="mvn -q -B"
case $(uname -s) in Darwin) OS=osx ;; *) OS=linux ;; esac
case $(uname -m) in aarch64 | arm64) ARCH=aarch_64 ;; *) ARCH=x86_64 ;; esac
(cd "$ICE_HOME/java" && ./gradlew -q --no-daemon $GRADLE_FLAGS :ice:jar)
rm -rf build
mkdir -p build/ice build/grpc build/tools build/generated

$MVN dependency:copy-dependencies -DoutputDirectory=build/grpc -DincludeScope=runtime
GRPC_VERSION=$(ls build/grpc | sed -n 's/^grpc-netty-shaded-\(.*\)\.jar$/\1/p')
PROTOBUF_VERSION=$(ls build/grpc | sed -n 's/^protobuf-java-\([0-9.]*\)\.jar$/\1/p')
for tool in com.google.protobuf:protoc:"$PROTOBUF_VERSION" io.grpc:protoc-gen-grpc-java:"$GRPC_VERSION"; do
    $MVN dependency:copy -Dartifact="$tool:exe:$OS-$ARCH" -DoutputDirectory=build/tools -Dmdep.stripVersion=true
done
chmod +x build/tools/*

"$ICE_HOME/cpp/bin/slice2java" --output-dir build/generated ../slice/Perf.ice
build/tools/protoc-$OS-$ARCH.exe -I ../proto --java_out=build/generated --grpc-java_out=build/generated \
    --plugin=protoc-gen-grpc-java="$PWD/build/tools/protoc-gen-grpc-java-$OS-$ARCH.exe" ../proto/perf.proto

cp "$ICE_HOME"/java/lib/ice-[0-9]*[0-9].jar build/ice/
javac -nowarn -d build/ice/classes -cp "build/ice/*" Harness.java IceServer.java IceClient.java \
    $(find build/generated/com/zeroc/perf/ice -name '*.java')
javac -nowarn -d build/grpc/classes -cp "build/grpc/*" Harness.java GrpcServer.java GrpcClient.java \
    $(find build/generated/com/zeroc/perf/grpc -name '*.java')
ls -d build/ice/* build/grpc/grpc-netty-shaded*
