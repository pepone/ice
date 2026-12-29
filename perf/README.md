# Ice and gRPC benchmarks

This suite measures Ice and gRPC in the same language, with the same payload, on the same machine, and reports every
row, including the ones Ice loses.

## Run it

`perf/run.sh` builds Ice for C++, installs gRPC, builds every language it can and runs the full comparison. It needs the
[C++ build dependencies](../cpp/BUILDING.md) and Python 3.12 or later. To do it step by step:

```shell
perf/cpp/build.sh          # one build.sh per language; each says what it needs
perf/bench.py cpp          # about 6 minutes: every published row, 3 rounds
perf/bench.py cpp --quick  # under 1 minute: 1 round, no TLS, no 10 MB payload
perf/bench.py              # every language in languages.json
```

`--check` exits with 1 unless Ice wins every cell. `--workloads FILE` runs other rows. `--out FILE` saves the result.
Run it on an idle machine. The suite takes a lock so that two runs never overlap, repeats a run in which other programs
used more than 5% of the CPU, and marks a row as disturbed when it could not get a quiet one.

### Run over a network

```shell
perf/bench.py cpp --server user@10.0.0.2
```

The clients run here and the servers on the other machine, which `bench.py` reaches with ssh. Both machines need the same
commit, built (`BUILD_ONLY=1 perf/run.sh`), and the server's TCP ports 20000 to 20099 must be open to this machine. The
CPU and memory columns add up both machines. [RUNBOOK.md](RUNBOOK.md) has the steps for each kind of machine.

### Compare two versions of Ice

```shell
perf/bench.py cpp --quick --rounds 5 --against ../ice-main --check
```

This runs the Ice programs of this source tree against those of another built tree, alternating them on the same machine,
and fails when a cell is more than `--tolerance` slower. `.github/workflows/perf.yml` does it for every pull request.
Shared CI runners are too uneven to compare with numbers stored from an earlier run.

## What is measured

Each client thread calls `echo` and waits for the reply before its next call. A row is a payload size, a number of client
threads, a number of connections, and TCP or TLS. The reply carries the same payload as the request. For each row:

| Column | Meaning |
| --- | --- |
| `p50_us`, `p99_us` | Round trip, median and 99th percentile, over every call after the warm-up |
| `calls_s` | Calls per second over all threads |
| `cpu_us_call` | CPU time of client and server together, with their child processes, per call |
| `rss_mb` | Peak resident memory of client and server together |

Every round starts a new server and a new client, and rounds alternate which framework goes first. Ice wins a cell when
its median is better and most paired rounds agree. The saved result keeps each round, so you can apply your own rule.

## Fairness

- Released, optimized gRPC packages, never our own build of gRPC.
- Default settings on both sides, except where a row can't run without a change: the maximum message size (Ice allows
  1 MB, gRPC 4 MB), and one connection per channel where a row asks for several.
- Two settings in gRPC's favor. Its JavaScript client raises the HTTP/2 flow control window from 64 KB to 4 MB, which
  doubles its throughput from 100 KB up. Its C# server raises the window of a stream from 768 KB to 16 MB, as the gRPC
  performance guide recommends for large messages, for 6% to 18% more calls per second at 100 KB and 10 MB.
- gRPC uses the API its performance guide recommends in each language. If you maintain gRPC and would configure it
  differently, open a pull request.
- gRPC for Python has two servers, and neither is always faster. The suite uses the synchronous one, which is faster with
  one thread. The asyncio one (`python/grpc_server_aio.py`) serves about 40% more calls per second at 1 KB with 8 threads.
- In C#, threads are concurrent async loops, since gRPC is faster with async calls in most rows. Both clients use the
  server garbage collector, which roughly halves gRPC's memory.
- TLS authenticates the server only, on both sides, with the same certificate.
- By default client and server share one machine over loopback, so rows show the cost of the RPC layer, not of a network.
  Use `--server` for two machines. A slow network hides the difference between the frameworks: read the CPU column there.

## Limits

- Ice for JavaScript, PHP, Ruby and MATLAB have no server, and gRPC has none for PHP: both clients then call the C++
  server of their own framework.
- Ice for JavaScript has no plain TLS transport: in its TLS rows Ice runs over secure WebSocket (`wss`), while gRPC runs
  over TLS. Threads are concurrent calls in one event loop.
- PHP has no threads: the client starts one process per thread, each with its own connection, like PHP-FPM workers. Rows
  with 8 threads therefore always use 8 connections, and memory is the sum over the processes, which counts a page
  that they share once per process.
- Ice for PHP maps a byte sequence to an array of integers, and protobuf maps `bytes` to a string. Each client sends and
  receives what its API offers, so the PHP rows with a large payload include the cost of that array: 16 bytes per
  element.
- Ice for Swift runs on macOS and iOS only, so the Swift comparison needs a Mac. Both APIs are asynchronous there: a
  client thread is a Swift task.
- MATLAB is left out: gRPC has no MATLAB implementation to compare with.

## Add a language

Add `perf/<language>/` with a `build.sh`, and its commands to `languages.json`. The programs must behave as follows.

- Server: `--host ADDR --port N --tls 0|1 --certs DIR`. Listen on ADDR (default 127.0.0.1), print `READY`, run until killed.
- Client: the same options, and `--payload BYTES --threads N --connections N --seconds S --warmup S`. Thread `t` uses
  connection `t % connections`. Each thread warms up; when all are done print `START`, then measure for S seconds, then
  print `END` and one line of JSON: `{"calls":N,"elapsed_s":S,"p50_us":X,"p99_us":X}`. Check the size of each reply.
