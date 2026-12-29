# Java, 2026-12-29

Ice with the reworked Java runtime, on Linux. The machine is a virtual one with 4 vCPUs, and client and server share it. Each cell is the median of 3 rounds, after 10 seconds of warm-up.

Ice wins 116 of 120 cells, ties 1 and loses 3:

- The 99th percentile at 10 MB over TLS with 8 threads on 8 connections (364 against 238 ms). This repeated in longer runs. Ice does the TLS work of all connections in one thread by default.
- The calls per second of the same row (51.7 against 53.5), and the 99th percentile of the same row over TCP (171 against 145 ms). Ice won both in longer runs.
- The 99th percentile at 1 KB over TLS with 8 threads on 1 connection is a tie.
