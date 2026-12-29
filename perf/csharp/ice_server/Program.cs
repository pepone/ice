// Copyright (c) ZeroC, Inc.

var o = new Perf.Options(args);
var properties = new Ice.Properties();
properties.setProperty("Ice.MessageSizeMax", "0"); // the default 1 MB is below the 10 MB payload
if (o.Tls)
{
    properties.setProperty("IceSSL.CertFile", $"{o.Certs}/server.p12");
    properties.setProperty("IceSSL.Password", "password");
    properties.setProperty("IceSSL.VerifyPeer", "0"); // server-only authentication, as in gRPC
}
using var communicator = new Ice.Communicator(new Ice.InitializationData { properties = properties });
Ice.ObjectAdapter adapter = communicator.createObjectAdapterWithEndpoints(
    "Echo",
    $"{(o.Tls ? "ssl" : "tcp")} -h {o.Host} -p {o.Port}");
adapter.add(new EchoI(), Ice.Util.stringToIdentity("echo"));
adapter.activate();
Console.WriteLine("READY");
communicator.waitForShutdown();

internal sealed class EchoI : Perf.EchoDisp_
{
    public override byte[] echo(byte[] payload, Ice.Current current) => payload;
}
