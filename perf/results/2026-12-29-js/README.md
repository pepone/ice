# JavaScript, 2026-12-29

Measured at commit e2dd2fd3e7: the JavaScript runtime is changed, the C++ server's Ice library is not. The machine is a virtual one with 4 vCPUs, and client and server share it. Each cell is the median of 3 rounds.

Only the TCP rows are here: Ice wins 58 of 60 cells. It loses the median and the calls per second at 10 MB with 1 thread.

- The TLS rows of this run are left out. They used a WebSocket client that is no longer in Ice, which keeps the standard `WebSocket` class. They will be measured again.
- gRPC runs with a 4 MB flow control window instead of the default 64 KB, which makes it faster.
