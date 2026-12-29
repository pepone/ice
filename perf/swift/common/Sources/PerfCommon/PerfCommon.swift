// Copyright (c) ZeroC, Inc.

import Foundation

public struct Options: Sendable {
    public var host = "127.0.0.1"
    public var port = 0
    public var tls = false
    public var certs = "certs"
    public var payload = 0
    public var threads = 1
    public var connections = 1
    public var seconds = 1.0
    public var warmup = 1.0

    public init() {
        let args = CommandLine.arguments
        for i in stride(from: 1, to: args.count - 1, by: 2) {
            let value = args[i + 1]
            switch args[i] {
            case "--host": host = value
            case "--port": port = Int(value)!
            case "--tls": tls = value != "0"
            case "--certs": certs = value
            case "--payload": payload = Int(value)!
            case "--threads": threads = Int(value)!
            case "--connections": connections = Int(value)!
            case "--seconds": seconds = Double(value)!
            case "--warmup": warmup = Double(value)!
            default: fatalError("unknown option \(args[i])")
            }
        }
    }
}

/// Prints a line that bench.py waits for. stdout is a pipe there, so it isn't line buffered.
public func printLine(_ line: String) {
    FileHandle.standardOutput.write(Data((line + "\n").utf8))
}

/// Closed loop: each client thread issues its next call when the previous one returns. Every call is async in both
/// frameworks, so a client thread is a task, and the tasks run on Swift's own thread pool. `call` must check the reply.
public func runClient(_ o: Options, _ call: @escaping @Sendable (_ thread: Int) async throws -> Void) async throws {
    let clock = ContinuousClock()

    try await withThrowingTaskGroup(of: Void.self) { group in
        for t in 0..<o.threads {
            group.addTask {
                let end = clock.now + .seconds(o.warmup)
                repeat {
                    try await call(t)
                } while clock.now < end
            }
        }
        try await group.waitForAll()
    }

    printLine("START")
    let start = clock.now
    let stop = start + .seconds(o.seconds)
    var all: [Float] = []
    try await withThrowingTaskGroup(of: [Float].self) { group in
        for t in 0..<o.threads {
            group.addTask {
                var samples: [Float] = []
                samples.reserveCapacity(1 << 16)
                var begin = clock.now
                repeat {
                    try await call(t)
                    let end = clock.now
                    samples.append(Float((end - begin) / .microseconds(1)))
                    begin = end
                } while begin < stop
                return samples
            }
        }
        for try await samples in group {
            all += samples
        }
    }
    let elapsed = (clock.now - start) / .seconds(1)
    printLine("END")

    all.sort()
    func percentile(_ p: Double) -> Float { all[min(all.count - 1, Int(p * Double(all.count)))] }
    printLine(
        "{\"calls\":\(all.count),\"elapsed_s\":\(elapsed),\"p50_us\":\(percentile(0.5)),\"p99_us\":\(percentile(0.99))}")
}
