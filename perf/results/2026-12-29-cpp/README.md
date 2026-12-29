# C++ core, and the languages that use it, 2026-12-29

Measured at commit 741c646ccd, with the faster C++ core. The machine is a virtual one with 4 vCPUs, and client and server
share it. Each cell is the median of 3 rounds.

| File | Wins | Losses |
|---|---|---|
| `cpp.json` | 115 | 5 |
| `python.json` | 120 | 0 |
| `ruby.json` | 120 | 0 |
| `js.json` | 109 | 11 |
| `php.json` | 82 | 38 |

JavaScript, PHP and Ruby are clients of the C++ server. JavaScript only gains from the faster server.

- JavaScript loses only at 10 MB over TLS (wss), where Node.js 22 masks each WebSocket message one byte at a time.
- PHP loses all 30 cells at 10 MB and 8 at 100 KB: a byte sequence becomes a PHP array, which uses 16 bytes per element.

## C++

Ice wins 115 of 120 cells and loses 5, all at 10 MB with 8 threads on 8 connections: the median and the calls per second
over TCP and over TLS, and the 99th percentile over TLS. By default, an Ice server reads, dispatches and writes with a
single thread, which does all the copying in these rows.

- The median round trip over TCP is 11 µs for an empty call and 12 µs for 1 KB.
- Do not compare this file with `../2026-12-29-baseline/cpp.json` to see how much Ice changed: the machine was faster this
  time. The median of gRPC, which did not change, improved by a factor of 1.0 to 2.4 between the two runs. Comparisons
  between Ice and gRPC are valid, since both run in turn in each round.
