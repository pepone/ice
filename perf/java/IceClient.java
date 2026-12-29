// Copyright (c) ZeroC, Inc.

import com.zeroc.Ice.Communicator;
import com.zeroc.Ice.InitializationData;
import com.zeroc.Ice.Properties;
import com.zeroc.perf.ice.EchoPrx;

import java.io.FileInputStream;
import java.security.KeyStore;
import java.security.cert.CertificateFactory;

import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManagerFactory;

final class IceClient {
    public static void main(String[] args) throws Exception {
        var options = new Harness(args);
        var initData = new InitializationData();
        initData.properties = new Properties();
        initData.properties.setProperty("Ice.MessageSizeMax", "0"); // the default 1 MB is below the 10 MB payload
        if (options.tls) {
            var context = trustOnly(options.certs + "/ca.pem");
            initData.clientSSLEngineFactory = (host, port) -> context.createSSLEngine(host, port);
        }
        try (var communicator = new Communicator(initData)) {
            var endpoint = "echo:" + (options.tls ? "ssl" : "tcp") + " -h " + options.host + " -p " + options.port;
            var proxies = new EchoPrx[options.connections];
            for (int i = 0; i < proxies.length; ++i) {
                proxies[i] = EchoPrx.createProxy(communicator, endpoint).ice_connectionId(String.valueOf(i));
            }
            var payload = options.newPayload();
            options.runClient(t -> {
                if (proxies[t % proxies.length].echo(payload).length != payload.length) {
                    throw new IllegalStateException("unexpected reply size");
                }
            });
        }
    }

    /** IceSSL.Truststore reads only Java key stores, so load the PEM file here. */
    private static SSLContext trustOnly(String pemFile) throws Exception {
        var trusted = KeyStore.getInstance("PKCS12");
        trusted.load(null, null);
        try (var in = new FileInputStream(pemFile)) {
            trusted.setCertificateEntry("ca", CertificateFactory.getInstance("X.509").generateCertificate(in));
        }
        var trustManagers = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
        trustManagers.init(trusted);
        var context = SSLContext.getInstance("TLS");
        context.init(null, trustManagers.getTrustManagers(), null);
        return context;
    }
}
