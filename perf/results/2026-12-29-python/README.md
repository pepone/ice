# Python, 2026-12-29

Measured at commit c610b6ca13: Ice for Python is changed, the C++ core under it is not. The machine is a virtual one with 4 vCPUs, and client and server share it. Each cell is the median of 3 rounds.

Ice wins 118 of 120 cells. It loses the median and the calls per second at 10 MB over TLS with 8 threads on 1 connection.

- Two wins at 10 MB with 8 threads on 8 connections are narrow: the 99th percentile over TCP and over TLS, by about 2%.
- gRPC uses its synchronous server. Its asyncio server is faster at 1 KB with 8 threads, by about 40% to 50%, which leaves Ice far ahead.
