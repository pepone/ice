# Copyright (c) ZeroC, Inc.
import sys

import Ice
from common import options, run_client

sys.path.insert(0, __file__.rsplit("/", 1)[0] + "/generated")
import Perf  # noqa: E402

o = options()
data = Ice.InitializationData()
data.properties = Ice.Properties()
data.properties.setProperty("Ice.MessageSizeMax", "0")  # the default 1 MB is below the 10 MB payload
if o.tls:
    data.properties.setProperty("IceSSL.CAs", f"{o.certs}/ca.pem")
with Ice.initialize(initData=data) as communicator:
    endpoint = f"echo:{'ssl' if o.tls else 'tcp'} -h {o.host} -p {o.port}"
    proxies = [Perf.EchoPrx(communicator, endpoint).ice_connectionId(str(i)) for i in range(o.connections)]
    payload = b"\x5a" * o.payload

    def call(t):
        if len(proxies[t % o.connections].echo(payload)) != o.payload:
            raise RuntimeError("bad reply")

    run_client(o, call)
