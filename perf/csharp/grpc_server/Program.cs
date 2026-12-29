// Copyright (c) ZeroC, Inc.

using Grpc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Perf.Grpc;
using System.Net;
using System.Security.Cryptography.X509Certificates;

var o = new Perf.Options(args);
WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.Services.AddGrpc(options => options.MaxReceiveMessageSize = null); // the default 4 MB is below 10 MB
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(
    options =>
    {
        options.Limits.MaxRequestBodySize = null; // the default is 30 MB
        // The gRPC performance guide recommends larger windows for messages of more than 768 KB. Larger ones in the client
        // too help some rows and slow others: HttpClient grows its windows itself.
        options.Limits.Http2.InitialConnectionWindowSize = 32 * 1024 * 1024;
        options.Limits.Http2.InitialStreamWindowSize = 16 * 1024 * 1024;
        options.Listen(
            IPAddress.Parse(o.Host),
            o.Port,
            listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                if (o.Tls)
                {
                    listen.UseHttps(
                        X509CertificateLoader.LoadPkcs12FromFile($"{o.Certs}/server.p12", "password"));
                }
            });
    });
WebApplication app = builder.Build();
app.MapGrpcService<EchoService>();
await app.StartAsync();
Console.WriteLine("READY");
await app.WaitForShutdownAsync();

internal sealed class EchoService : Echo.EchoBase
{
    // Data is a ByteString that the reply shares with the request, without a copy.
    public override Task<Payload> Echo(Payload request, ServerCallContext context) => Task.FromResult(request);
}
