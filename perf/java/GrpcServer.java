// Copyright (c) ZeroC, Inc.

import com.zeroc.perf.grpc.EchoGrpc;
import com.zeroc.perf.grpc.Payload;

import io.grpc.TlsServerCredentials;
import io.grpc.InsecureServerCredentials;
import io.grpc.netty.shaded.io.grpc.netty.NettyServerBuilder;
import io.grpc.stub.StreamObserver;

import java.io.File;
import java.net.InetSocketAddress;

final class GrpcServer {
    static final class EchoService extends EchoGrpc.EchoImplBase {
        @Override
        public void echo(Payload request, StreamObserver<Payload> observer) {
            observer.onNext(request); // no copy: messages are immutable
            observer.onCompleted();
        }
    }

    public static void main(String[] args) throws Exception {
        var options = new Harness(args);
        var credentials = options.tls
            ? TlsServerCredentials.create(
                new File(options.certs, "server.pem"),
                new File(options.certs, "server.key"))
            : InsecureServerCredentials.create();
        var builder = NettyServerBuilder
            .forAddress(new InetSocketAddress(options.host, options.port), credentials)
            .maxInboundMessageSize(Integer.MAX_VALUE) // the default 4 MB is below the 10 MB payload
            .addService(new EchoService());
        if (!Boolean.getBoolean("perf.defaultExecutor")) {
            builder.directExecutor(); // faster than the default executor here, and safe: echo never blocks
        }
        var server = builder.build().start();
        System.out.println("READY");
        server.awaitTermination();
    }
}
