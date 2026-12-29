// Copyright (c) ZeroC, Inc.

using Google.Protobuf;
using Grpc.Net.Client;
using Perf.Grpc;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

var o = new Perf.Options(args);
var clients = new Echo.EchoClient[o.Connections];
for (int i = 0; i < clients.Length; ++i)
{
    // Each channel has its own handler, so its own connection.
    var handler = new SocketsHttpHandler { EnableMultipleHttp2Connections = false };
    if (o.Tls)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificateFromFile($"{o.Certs}/ca.pem"));
        handler.SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy };
    }
    var channel = GrpcChannel.ForAddress(
        $"{(o.Tls ? "https" : "http")}://{o.Host}:{o.Port}",
        new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = null // the default 4 MB is below the 10 MB payload
        });
    clients[i] = new Echo.EchoClient(channel);
}
byte[] bytes = new byte[o.Payload];
Array.Fill(bytes, (byte)0x5a);
var payload = new Payload { Data = UnsafeByteOperations.UnsafeWrap(bytes) };
await Perf.Client.RunAsync(
    o,
    async t => Check(await clients[t % clients.Length].EchoAsync(payload)));

void Check(Payload reply)
{
    if (reply.Data.Length != bytes.Length)
    {
        Environment.FailFast("wrong reply size");
    }
}
