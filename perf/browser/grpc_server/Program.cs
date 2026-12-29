// Copyright (c) ZeroC, Inc.

// The server of perf/csharp with the gRPC-Web middleware. It also serves the page, so that calls are same-origin and need
// no CORS preflight.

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
        options.Limits.Http2.InitialConnectionWindowSize = 32 * 1024 * 1024;
        options.Limits.Http2.InitialStreamWindowSize = 16 * 1024 * 1024;
        options.Listen(
            IPAddress.Parse(o.Host),
            o.Port,
            listen =>
            {
                // Browsers use HTTP/2 over TLS only.
                listen.Protocols = o.Tls ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http1;
                if (o.Tls)
                {
                    listen.UseHttps(
                        X509CertificateLoader.LoadPkcs12FromFile($"{o.Certs}/server.p12", "password"));
                }
            });
    });
WebApplication app = builder.Build();
app.UseRouting();
app.UseGrpcWeb();
app.MapGrpcService<EchoService>().EnableGrpcWeb();
string www = Path.Combine(AppContext.BaseDirectory, "../www");
app.MapGet(
    "/{file}",
    (string file, HttpContext context) =>
    {
        // Cross-origin isolation gives performance.now() its finest resolution.
        context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
        context.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        return Results.File(
            Path.GetFullPath(Path.Combine(www, Path.GetFileName(file))),
            file.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/html");
    });
await app.StartAsync();
Console.WriteLine("READY");
await app.WaitForShutdownAsync();

internal sealed class EchoService : Echo.EchoBase
{
    // Data is a ByteString that the reply shares with the request, without a copy.
    public override Task<Payload> Echo(Payload request, ServerCallContext context) => Task.FromResult(request);
}
