// Copyright (c) ZeroC, Inc.

import { Ice } from "@zeroc/ice";
import { options, runClient } from "./common.js";
import { Perf } from "./generated/Perf.js";

const o = options();
const initData = new Ice.InitializationData();
initData.properties = new Ice.Properties();
initData.properties.setProperty("Ice.MessageSizeMax", "0"); // the default 1 MB is below the 10 MB payload
const communicator = Ice.initialize(initData);

// Ice for JavaScript has no ssl transport: its only TLS transport is wss.
const endpoint = `echo:${o.tls ? "wss" : "tcp"} -h 127.0.0.1 -p ${o.port}`;
const proxies = [];
for (let i = 0; i < o.connections; ++i) {
    proxies.push(new Perf.EchoPrx(communicator, endpoint).ice_connectionId(`${i}`));
}
const payload = new Uint8Array(o.payload).fill(0x5a);

await runClient(o, async t => {
    if ((await proxies[t % o.connections].echo(payload)).length !== o.payload) {
        throw new Error("bad reply");
    }
});
await communicator.destroy();
