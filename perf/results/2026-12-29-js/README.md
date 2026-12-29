# JavaScript, 2026-12-29

Ice with the reworked JavaScript runtime, in Node.js 22. The C++ server uses the unmodified Ice library. The machine is a virtual one with 4 vCPUs, and client and server share it. Each cell is the median of 3 rounds.

Ice wins 106 of 120 cells, ties 1 and loses 13. All the losses are at 10 MB:

- TCP: Ice wins 58 of 60 cells. It loses the median and the calls per second with 1 thread.
- TLS: Ice wins 48 of 60 cells and ties 1. At 10 MB it loses everything except memory, and the 99th percentile with 8 threads on 1 connection.

Notes:

- The file combines two runs: the TCP rows at commit e2dd2fd3e7, the TLS rows at 409113cb6d or later, with the standard `WebSocket` class and the 1 MB default of `Ice.WS.MaxBufferedAmount`.
- Another program used 8% of the machine during the TLS row with an empty payload and 1 thread.
- gRPC runs with a 4 MB flow control window instead of the default 64 KB, which makes it faster.
