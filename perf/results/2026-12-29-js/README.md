# JavaScript, 2026-12-29

Measured at commit e2dd2fd3e7: the JavaScript runtime is changed, the C++ server's Ice library is not. The machine is a virtual one with 4 vCPUs, and client and server share it. Each cell is the median of 3 rounds.

Ice wins 115 of 120 cells and loses 5. The baseline had 97 wins, 1 tie and 22 losses.

- The 5 losses are at 10 MB with 1 thread: median and calls per second over TCP, and median, calls per second and CPU over TLS.
- The TLS rows compare Ice over `wss` with gRPC over TLS, because Ice for JavaScript has no plain TLS transport.
- gRPC runs with a 4 MB flow control window instead of the default 64 KB, which makes it faster.
