# Copyright (c) ZeroC, Inc.
import sys
from concurrent import futures

import grpc
from common import options

sys.path.insert(0, __file__.rsplit("/", 1)[0] + "/generated")
import perf_pb2_grpc  # noqa: E402


class Echo(perf_pb2_grpc.EchoServicer):
    def Echo(self, request, context):
        return request


o = options()
server = grpc.server(
    futures.ThreadPoolExecutor(max_workers=10),  # as in gRPC's own examples
    options=[("grpc.max_receive_message_length", -1)],  # the default 4 MB is below the 10 MB payload
)
perf_pb2_grpc.add_EchoServicer_to_server(Echo(), server)
address = f"127.0.0.1:{o.port}"
if o.tls:
    key, cert = (open(f"{o.certs}/server.{x}", "rb").read() for x in ("key", "pem"))
    server.add_secure_port(address, grpc.ssl_server_credentials([(key, cert)]))
else:
    server.add_insecure_port(address)
server.start()
print("READY", flush=True)
server.wait_for_termination()
