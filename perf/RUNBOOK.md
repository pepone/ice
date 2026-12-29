# Benchmark runbook for an agent on a test machine

You are on a machine that someone lends for a benchmark of Ice against gRPC. Follow the section for this machine, then
**Report back**. Read [README.md](README.md) first: it says what is measured and what fair means here.

## Rules

- Report what you measure, including rows Ice loses and steps that failed. Never estimate or fill in a number.
- Don't change Ice's runtime, the workloads, or how either framework is configured. If the suite itself doesn't run on this
  machine, fix it under `perf/`, in its own commit, and say so in the report.
- Ask the person before you install system packages, change a system setting, or start anything that costs money.
- The machine must be idle: ask the person to close other programs, plug in a laptop, and turn off sleep. Don't compile
  or browse during a run. `bench.py` marks a row `disturbed` when other programs used more than 5% of the CPU.
- Push only to your own branch `perf-results/<machine>-<os>`. Don't open pull requests and don't push to other branches.

## Get the source

```shell
git clone -b BRANCH https://github.com/pepone/ice
cd ice
git switch -c perf-results/<machine>-<os>
```

BRANCH is the one the person names:

- `claude/perf-baseline`: Ice as it is on `main`, with this suite. For the numbers before the work.
- `claude/perf-vs-grpc`: the same suite with the changes to Ice. For the numbers after it.

`perf/run.sh` rebuilds Ice, so one checkout can switch between them.

## Linux

1. Install the C++ dependencies in [cpp/BUILDING.md](../cpp/BUILDING.md) and Python 3.12 or later. For the other languages,
   install what the first lines of `perf/<language>/build.sh` ask for. A language you can't build is skipped and named.
2. Check that the suite works, about 1 minute after the build:

   ```shell
   BUILD_ONLY=1 perf/run.sh
   perf/bench.py cpp --quick
   ```

3. Run everything. C++ takes about 6 minutes; allow 2 hours for all languages.

   ```shell
   perf/run.sh
   ```

4. If a row is `disturbed`, find the cause, then run that language again.

## macOS

For Apple silicon. Nothing in the suite has run on a Mac yet, so expect a fix or two on the first run. This is the only
place where Ice for Swift is measured.

1. The person does this once, because it asks for a password: install Xcode 16.3 or later (the Command Line Tools alone
   are not enough), [Homebrew](https://brew.sh) and `brew install python node`, then

   ```shell
   sudo xcode-select -s /Applications/Xcode.app
   sudo xcodebuild -license accept
   sudo xcodebuild -runFirstLaunch
   ```

2. Check that `swift --version` is 6.1 or later and `python3 --version` is 3.12 or later: Xcode's own Python is older.
3. The source directory must be named `ice`, because Swift derives the package name from it. Build:

   ```shell
   BUILD_ONLY=1 perf/run.sh cpp swift
   ```

   It installs `mcpp` and `lmdb` with Homebrew when they are missing. It must end with `Built: cpp swift. Not built:` and
   nothing after that.
4. Check that both work, with TLS too, because TLS uses different code on macOS. On `FAILED`, read `/tmp/perf.log`.

   ```shell
   export PERF_LOG=/tmp/perf.log
   perf/bench.py cpp swift --quick
   echo '{"payloads": [0, 10485760], "tls": [true], "clients": [{"threads": 8, "connections": 8}]}' > /tmp/tls.json
   perf/bench.py cpp swift --workloads /tmp/tls.json --rounds 1
   ```

5. Run everything, about 6 minutes per language. If many rows are `disturbed`, Spotlight is probably still indexing the
   build output: wait and repeat.

   ```shell
   caffeinate -ims perf/bench.py cpp swift --out perf/results/local/mac.json
   ```

6. Then try the other languages: `caffeinate -ims perf/run.sh js python java csharp ruby php`.
7. Run the tests of Ice for Swift and report the counts: `make -C swift`, then `python3 allTests.py --all` in `swift`.

`rss_mb` is the peak memory footprint here, not resident memory: don't compare it with Linux. With two machines, the
macOS firewall can ask whether each server program may accept connections: the person has to allow it.

## Windows

The suite has never run on Windows. `bench.py` and `usage.py` have Windows code that is untested, and the C++ programs have
no Windows build. So this is a small port, in this order:

1. Build Ice for C++ in Release x64 with Visual Studio 2022, as [cpp/BUILDING.md](../cpp/BUILDING.md) says. Git for Windows
   provides `sh` and `openssl`, which `perf/certs/make-certs.sh` needs. Run `bench.py` with Python 3.12 or later.
2. Add `perf/cpp/build.ps1`: it does what `build.sh` does and puts the four programs, with the DLLs they load, in
   `perf/cpp/build`. Use an optimized, released gRPC 1.86.1 package, for example conda-forge's `libgrpc` for `win-64`.
3. Check `usage.py` against Task Manager: CPU time and peak working set of a running client and server.
4. Run `python perf/bench.py cpp --quick`, then `python perf/bench.py cpp --out perf/results/local/windows.json`.
5. Then C#, the language that matters most on Windows, then Java and Python, the same way.

## Two machines

This works for two machines on a local network, of different kinds too, and for two cloud machines.

1. Use a cable, not Wi-Fi. On both machines, get the source at the same commit and run `BUILD_ONLY=1 perf/run.sh`.
2. The client machine must reach the server machine with `ssh` without a password, and its TCP ports 20000 to 20099.
3. Measure the network and keep the output for the report. For example, with `iperf3 -s` on the server:

   ```shell
   ping -c 50 SERVER
   iperf3 -c SERVER -t 60
   ```

4. Run from the client machine. SERVER is the address on the network you want to measure, for example the private one. If
   ssh uses another address, name that one in `--server`.

   ```shell
   perf/bench.py cpp --server USER@SERVER --server-address SERVER --out perf/results/local/network-cpp.json
   ```

   `--server-dir` names the source tree there (default `~/ice`), and `--server-python` its Python, which on a Mac is
   usually `/opt/homebrew/bin/python3`.
5. Where a payload fills the link, both frameworks show the speed of the link: say which rows did. CPU per call still
   shows the difference.

### Cloud machines

Before you create anything, tell the person the provider, machine types, expected hours and the current price from the
provider's price page, and wait for a yes. When the results are pushed, delete the machines and confirm that nothing is
left that costs money.

- Two machines of the same type in the same zone, on a private network, Ubuntu 24.04, 8 or more vCPUs.
- Never burstable or shared-CPU types (AWS `t` types, Hetzner `CX` and `CPX`): their speed changes during a run.
- AWS: a cluster placement group. For example `c6in.4xlarge` for x86 and `c7gn.4xlarge` for ARM. Bandwidth given as "up to"
  is a burst: the 60-second `iperf3` shows what really holds.
- Hetzner: dedicated vCPUs (`CCX`) on a private network, or two dedicated servers.
- Open ssh to the person's address only, and ports 20000 to 20099 only between the two machines.

## Report back

Copy the results to `perf/results/<date>-<machine>-<os>/`, with a `REPORT.md` that has:

- the machine: model, CPU, memory, operating system, compiler and runtime versions, power settings;
- the commit that was measured, and what you changed under `perf/` to make it run;
- the last line that `bench.py` printed for each language, every row Ice lost, and every `disturbed` or failed row;
- for two machines: both of them, how they are connected, and the `ping` and `iperf3` output;
- what you did not do, and why.

Leave out host names, addresses, user names and serial numbers: the repository is public.

```shell
git add perf
git commit -m "Benchmark results of <machine> on <os>"
git push -u origin HEAD
```

Then give the person the branch name.
