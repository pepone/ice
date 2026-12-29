// Copyright (c) ZeroC, Inc.

var o = new Perf.Options(args);
var properties = new Ice.Properties();
properties.setProperty("Ice.MessageSizeMax", "0"); // the default 1 MB is below the 10 MB payload
if (o.Tls)
{
    properties.setProperty("IceSSL.CAs", $"{o.Certs}/ca.pem");
}
using var communicator = new Ice.Communicator(new Ice.InitializationData { properties = properties });
var proxies = new Perf.EchoPrx[o.Connections];
for (int i = 0; i < proxies.Length; ++i)
{
    Perf.EchoPrx proxy = Perf.EchoPrxHelper.createProxy(
        communicator,
        $"echo:{(o.Tls ? "ssl" : "tcp")} -h {o.Host} -p {o.Port}");
    proxies[i] = Perf.EchoPrxHelper.uncheckedCast(proxy.ice_connectionId($"{i}"));
}
byte[] payload = new byte[o.Payload];
Array.Fill(payload, (byte)0x5a);
await Perf.Client.RunAsync(
    o,
    async t => Check(await proxies[t % proxies.Length].echoAsync(payload)));

void Check(byte[] reply)
{
    if (reply.Length != payload.Length)
    {
        Environment.FailFast("wrong reply size");
    }
}
