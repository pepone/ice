// Copyright (c) ZeroC, Inc.

import fs from "node:fs";
import grpc from "@grpc/grpc-js";
import { options, runClient } from "./common.js";
import proto from "./generated/perf_pb.cjs";

const { Payload } = proto.perf;
const o = options();

// protobufjs static code: as fast as @grpc/proto-loader, with about 4 MB less memory.
const EchoClient = grpc.makeGenericClientConstructor({
    echo: {
        path: "/perf.Echo/Echo",
        requestStream: false,
        responseStream: false,
        requestSerialize: message => Payload.encode(message).finish(),
        requestDeserialize: buffer => Payload.decode(buffer),
        responseSerialize: message => Payload.encode(message).finish(),
        responseDeserialize: buffer => Payload.decode(buffer),
    },
});

const channelOptions = {
    "grpc.max_receive_message_length": -1, // the default 4 MB is below the 10 MB payload
    // grpc-js inherits the 64 KB HTTP/2 windows of Node.js; larger ones double its throughput from 100 KB up.
    "grpc-node.flow_control_window": 4 * 1024 * 1024,
    "grpc.use_local_subchannel_pool": 1, // one connection per channel
};
const credentials = o.tls
    ? grpc.credentials.createSsl(fs.readFileSync(`${o.certs}/ca.pem`))
    : grpc.credentials.createInsecure();
const clients = [];
for (let i = 0; i < o.connections; ++i) {
    clients.push(new EchoClient(`${o.host}:${o.port}`, credentials, channelOptions));
}
const payload = Payload.create({ data: Buffer.alloc(o.payload, 0x5a) });

await runClient(
    o,
    t =>
        new Promise((resolve, reject) => {
            clients[t % o.connections].echo(payload, (error, reply) => {
                if (error) {
                    reject(error);
                } else if (reply.data.length !== o.payload) {
                    reject(new Error("bad reply"));
                } else {
                    resolve();
                }
            });
        }),
);
clients.forEach(client => client.close());
