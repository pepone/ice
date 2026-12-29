# Copyright (c) ZeroC, Inc.
import asyncio
import sys

import grpc
from common import options

sys.path.insert(0, __file__.rsplit("/", 1)[0] + "/generated")
import perf_pb2_grpc  # noqa: E402


class Echo(perf_pb2_grpc.EchoServicer):
    async def Echo(self, request, context):
        return request


async def main():
    o = options()
    server = grpc.aio.server(options=[("grpc.max_receive_message_length", -1)])
    perf_pb2_grpc.add_EchoServicer_to_server(Echo(), server)
    address = f"{o.host}:{o.port}"
    if o.tls:
        key, cert = (open(f"{o.certs}/server.{x}", "rb").read() for x in ("key", "pem"))
        server.add_secure_port(address, grpc.ssl_server_credentials([(key, cert)]))
    else:
        server.add_insecure_port(address)
    await server.start()
    print("READY", flush=True)
    await server.wait_for_termination()


asyncio.run(main())
