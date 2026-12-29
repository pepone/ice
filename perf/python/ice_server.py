# Copyright (c) ZeroC, Inc.
import sys

import Ice
from common import options

sys.path.insert(0, __file__.rsplit("/", 1)[0] + "/generated")
import Perf  # noqa: E402


class EchoI(Perf.Echo):
    def echo(self, payload, current):
        return payload


o = options()
data = Ice.InitializationData()
data.properties = Ice.Properties()
data.properties.setProperty("Ice.MessageSizeMax", "0")  # the default 1 MB is below the 10 MB payload
if o.tls:
    data.properties.setProperty("IceSSL.CertFile", f"{o.certs}/server.pem")
    data.properties.setProperty("IceSSL.KeyFile", f"{o.certs}/server.key")
    data.properties.setProperty("IceSSL.VerifyPeer", "0")  # server-only authentication, as in gRPC
with Ice.initialize(initData=data) as communicator:
    adapter = communicator.createObjectAdapterWithEndpoints(
        "Echo", f"{'ssl' if o.tls else 'tcp'} -h {o.host} -p {o.port}"
    )
    adapter.add(EchoI(), Ice.stringToIdentity("echo"))
    adapter.activate()
    print("READY", flush=True)
    communicator.waitForShutdown()
    sys.exit(0)
