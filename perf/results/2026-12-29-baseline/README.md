# Baseline before any change to Ice

Measured on a 4-vCPU cloud machine that client and server share. Each cell is the median of 3 rounds.

- `cpp.json`: C++ as it is on main. Ice wins 103 of 120 cells, ties 2 and loses 15: 11 at 10 MB and 4 on the 99th
  percentile of small messages with 8 threads on 1 connection. This run replaces an earlier one whose memory figures left
  out the gRPC client. Two rows (1 KB and 100 KB over TCP, 8 threads on 8 connections) were measured a few minutes later,
  because the gRPC client had exited before it could be measured.
- `js.json`: measured before `bench.py` checked for other programs.
