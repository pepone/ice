// Copyright (c) ZeroC, Inc.

import EchoGrpc
import GRPCCore
import GRPCNIOTransportHTTP2
import PerfCommon

struct EchoService: Perf_Echo.SimpleServiceProtocol {
    func echo(request: Perf_Payload, context: ServerContext) async throws -> Perf_Payload {
        request
    }
}

let o = Options()
var security = HTTP2ServerTransport.Posix.TransportSecurity.plaintext
if o.tls {
    security = .tls(
        certificateChain: [.file(path: "\(o.certs)/server.pem", format: .pem)],
        privateKey: .file(path: "\(o.certs)/server.key", format: .pem))
}
let server = GRPCServer(
    transport: .http2NIOPosix(
        address: .ipv4(host: o.host, port: o.port),
        transportSecurity: security,
        config: .defaults {
            $0.rpc.maxRequestPayloadSize = .max  // the default 4 MB is below the 10 MB payload
        }),
    services: [EchoService()])
try await withThrowingDiscardingTaskGroup { group in
    group.addTask { try await server.serve() }
    _ = try await server.listeningAddress
    printLine("READY")
}
