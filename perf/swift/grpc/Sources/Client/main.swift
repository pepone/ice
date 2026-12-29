// Copyright (c) ZeroC, Inc.

import EchoGrpc
import Foundation
import GRPCCore
import GRPCNIOTransportHTTP2
import PerfCommon

let o = Options()
var security = HTTP2ClientTransport.Posix.TransportSecurity.plaintext
if o.tls {
    security = .tls { $0.trustRoots = .certificates([.file(path: "\(o.certs)/ca.pem", format: .pem)]) }
}
// Each client has its own connection.
let clients = try (0..<o.connections).map { _ in
    GRPCClient(
        transport: try .http2NIOPosix(
            target: .ipv4(address: o.host, port: o.port),
            transportSecurity: security))
}
var options = CallOptions.defaults
// The default 4 MB is below the 10 MB payload.
options.maxRequestMessageBytes = .max
options.maxResponseMessageBytes = .max

try await withThrowingTaskGroup(of: Void.self) { [options] group in
    for client in clients {
        group.addTask { try await client.runConnections() }
    }
    let stubs = clients.map { Perf_Echo.Client(wrapping: $0) }
    let payload = Perf_Payload.with { $0.data = Data(repeating: 0x5a, count: o.payload) }
    try await runClient(o) { t in
        let reply = try await stubs[t % stubs.count].echo(payload, options: options)
        guard reply.data.count == payload.data.count else { fatalError("unexpected reply size") }
    }
    clients.forEach { $0.beginGracefulShutdown() }
}
