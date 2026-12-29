// Copyright (c) ZeroC, Inc.

import com.google.protobuf.ByteString;
import com.zeroc.perf.grpc.EchoGrpc;
import com.zeroc.perf.grpc.Payload;

import io.grpc.InsecureChannelCredentials;
import io.grpc.ManagedChannel;
import io.grpc.TlsChannelCredentials;
import io.grpc.netty.shaded.io.grpc.netty.NettyChannelBuilder;

import java.io.File;

final class GrpcClient {
    public static void main(String[] args) throws Exception {
        var options = new Harness(args);
        var credentials = options.tls
            ? TlsChannelCredentials.newBuilder().trustManager(new File(options.certs, "ca.pem")).build()
            : InsecureChannelCredentials.create();
        var channels = new ManagedChannel[options.connections]; // each channel has its own connection
        var stubs = new EchoGrpc.EchoBlockingStub[options.connections];
        for (int i = 0; i < channels.length; ++i) {
            var builder = NettyChannelBuilder
                .forAddress(options.host, options.port, credentials)
                .maxInboundMessageSize(Integer.MAX_VALUE); // the default 4 MB is below the 10 MB payload
            if (!Boolean.getBoolean("perf.defaultExecutor")) {
                builder.directExecutor();
            }
            if (options.tls) {
                builder.overrideAuthority("localhost"); // the name in the certificate, whatever the host is
            }
            channels[i] = builder.build();
            stubs[i] = EchoGrpc.newBlockingStub(channels[i]);
        }
        var payload = Payload.newBuilder().setData(ByteString.copyFrom(options.newPayload())).build();
        options.runClient(t -> {
            if (stubs[t % stubs.length].echo(payload).getData().size() != options.payload) {
                throw new IllegalStateException("unexpected reply size");
            }
        });
        for (var channel : channels) {
            channel.shutdownNow();
        }
    }
}
