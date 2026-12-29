// Copyright (c) ZeroC, Inc.

import com.zeroc.Ice.Communicator;
import com.zeroc.Ice.Current;
import com.zeroc.Ice.Identity;
import com.zeroc.Ice.InitializationData;
import com.zeroc.Ice.Properties;
import com.zeroc.perf.ice.Echo;

final class IceServer {
    static final class EchoI implements Echo {
        @Override
        public byte[] echo(byte[] payload, Current current) {
            return payload;
        }
    }

    public static void main(String[] args) {
        var options = new Harness(args);
        var initData = new InitializationData();
        initData.properties = new Properties();
        initData.properties.setProperty("Ice.MessageSizeMax", "0"); // the default 1 MB is below the 10 MB payload
        if (options.tls) {
            initData.properties.setProperty("IceSSL.Keystore", options.certs + "/server.p12");
            initData.properties.setProperty("IceSSL.KeystorePassword", "password");
            initData.properties.setProperty("IceSSL.Password", "password");
            initData.properties.setProperty("IceSSL.VerifyPeer", "0"); // server-only authentication, as in gRPC
        }
        try (var communicator = new Communicator(initData)) {
            var adapter = communicator.createObjectAdapterWithEndpoints(
                "Echo",
                (options.tls ? "ssl" : "tcp") + " -h " + options.host + " -p " + options.port);
            adapter.add(new EchoI(), new Identity("echo", ""));
            adapter.activate();
            System.out.println("READY");
            communicator.waitForShutdown();
        }
    }
}
