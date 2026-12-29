# Copyright (c) ZeroC, Inc.
import sys

import grpc
from common import options, run_client

sys.path.insert(0, __file__.rsplit("/", 1)[0] + "/generated")
import perf_pb2  # noqa: E402
import perf_pb2_grpc  # noqa: E402

o = options()
channel_options = [
    ("grpc.max_receive_message_length", -1),  # the default 4 MB is below the 10 MB payload
    ("grpc.use_local_subchannel_pool", 1),  # one connection per channel
]
address = f"127.0.0.1:{o.port}"
stubs = []
for _ in range(o.connections):
    if o.tls:
        credentials = grpc.ssl_channel_credentials(open(f"{o.certs}/ca.pem", "rb").read())
        channel = grpc.secure_channel(address, credentials, channel_options)
    else:
        channel = grpc.insecure_channel(address, channel_options)
    stubs.append(perf_pb2_grpc.EchoStub(channel))
payload = perf_pb2.Payload(data=b"\x5a" * o.payload)


def call(t):
    if len(stubs[t % o.connections].Echo(payload).data) != o.payload:
        raise RuntimeError("bad reply")


run_client(o, call)
