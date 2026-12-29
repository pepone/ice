// Copyright (c) ZeroC, Inc.

import EchoIce
import Foundation
import Ice
import PerfCommon

let o = Options()
let properties = Ice.createProperties()
properties.setProperty(key: "Ice.MessageSizeMax", value: "0")  // the default 1 MB is below the 10 MB payload
if o.tls {
    properties.setProperty(key: "IceSSL.CAs", value: "\(o.certs)/ca.pem")
}
let communicator = try Ice.initialize(Ice.InitializationData(properties: properties))
let endpoint = "echo:\(o.tls ? "ssl" : "tcp") -h \(o.host) -p \(o.port)"
let echo = try makeProxy(communicator: communicator, proxyString: endpoint, type: EchoPrx.self)
let proxies = (0..<o.connections).map { echo.ice_connectionId(String($0)) }
let payload = ByteSeq(repeating: 0x5a, count: o.payload)
try await runClient(o) { t in
    let reply = try await proxies[t % proxies.count].echo(payload)
    guard reply.count == payload.count else { fatalError("unexpected reply size") }
}
communicator.destroy()
