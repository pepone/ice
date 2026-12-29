# PHP and Ruby, 2026-12-29

Measured at commit e2dd2fd3e7: the PHP and Ruby bindings are changed, the C++ core under them is not. The machine is a virtual one with 4 vCPUs, and client and server share it. Each cell is the median of 3 rounds.

| Language | Ice wins | Ice loses |
| --- | --- | --- |
| PHP | 75 | 45 |
| Ruby | 120 | 0 |

- PHP loses all 30 cells at 10 MB and 15 of 30 at 100 KB. Ice maps `sequence<byte>` to a PHP array with 16 bytes per element, and gRPC maps `bytes` to a string.
- The gRPC gem for Ruby has no AES instructions in its library, which makes gRPC slow over TLS at 100 KB and 10 MB. It is the library that `gem install grpc` installs.
- Ruby wins 10 MB over TCP with 1 thread by only 4% on the median.
