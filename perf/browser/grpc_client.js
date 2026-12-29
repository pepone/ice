// Copyright (c) ZeroC, Inc.

import { runClient } from "../js/common.js";
import { EchoPromiseClient } from "./build/generated/perf_grpc_web_pb.cjs";
import { Payload } from "./build/generated/perf_pb.cjs";

globalThis.run = async o => {
    // The browser decides how many connections it opens: o.connections has no effect.
    const client = new EchoPromiseClient(location.origin, null, {
        maxReceiveMessageSize: 0,
    }); // the default is 4 MB
    const payload = new Uint8Array(o.payload).fill(0x5a);
    await runClient(o, async () => {
        const request = new Payload();
        request.setData(payload);
        if ((await client.echo(request)).getData_asU8().length !== o.payload) {
            throw new Error("bad reply");
        }
    });
};
