// Copyright (c) ZeroC, Inc.

// Not a contender: posts the bytes of a gRPC-Web call with a bare fetch, to show how much of a call's time is the
// browser's HTTP stack and the server, whatever the client library.

import { runClient } from "../js/common.js";
import { Payload } from "./build/generated/perf_pb.cjs";

globalThis.run = async o => {
    const request = new Payload();
    request.setData(new Uint8Array(o.payload).fill(0x5a));
    const message = request.serializeBinary();
    const body = new Uint8Array(5 + message.length); // the flags byte, the length and the message
    new DataView(body.buffer).setUint32(1, message.length);
    body.set(message, 5);
    const init = {
        method: "POST",
        headers: {
            "Content-Type": "application/grpc-web+proto",
            "X-Grpc-Web": "1",
        },
        body,
    };
    await runClient(o, async () => {
        // The reply is the same message, followed by the trailers.
        const reply = await (await fetch("/perf.Echo/Echo", init)).arrayBuffer();
        if (reply.byteLength <= body.length || new DataView(reply).getUint32(1) !== message.length) {
            throw new Error("bad reply");
        }
    });
};
