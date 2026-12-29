# C#, 2026-12-29

Ice with the reworked C# runtime, on Linux. The machine is a virtual one with 4 vCPUs, and client and server share it. Each cell is the median of 3 rounds.

Ice wins 119 of 120 cells. It loses memory at 10 MB over TCP with 8 threads on 8 connections (687.3 against 686.7 MB).

- The file combines several runs. The rows up to 1 KB were measured before the gRPC server got the larger HTTP/2 windows that its guide recommends (0e9b13dd8b), the rows at 100 KB and 10 MB after.
- The row at 10 MB over TCP with 1 thread comes from a second run: in the first one, a gRPC client did not start within 60 seconds. This did not happen again in 50 more starts.
- Windows and macOS use different code to wait for sockets, and were not measured.
