// Copyright (c) ZeroC, Inc.

import EchoIce
import Ice
import PerfCommon

struct EchoI: Echo {
    func echo(payload: ByteSeq, current _: Current) async throws -> ByteSeq {
        payload
    }
}

let o = Options()
let properties = Ice.createProperties()
properties.setProperty(key: "Ice.MessageSizeMax", value: "0")  // the default 1 MB is below the 10 MB payload
if o.tls {
    properties.setProperty(key: "IceSSL.CertFile", value: "\(o.certs)/server.pem")
    properties.setProperty(key: "IceSSL.KeyFile", value: "\(o.certs)/server.key")
    properties.setProperty(key: "IceSSL.VerifyPeer", value: "0")  // server-only authentication, as in gRPC
}
let communicator = try Ice.initialize(Ice.InitializationData(properties: properties))
let adapter = try communicator.createObjectAdapterWithEndpoints(
    name: "Echo", endpoints: "\(o.tls ? "ssl" : "tcp") -h \(o.host) -p \(o.port)")
try adapter.add(servant: EchoI(), id: Ice.Identity(name: "echo"))
try adapter.activate()
printLine("READY")
await communicator.shutdownCompleted()
communicator.destroy()
