#!/usr/bin/env python3
# Copyright (c) ZeroC, Inc.
"""Runs the Ice and gRPC echo programs of each language and compares them. See README.md."""

import argparse
import fcntl
import json
import os
import pathlib
import platform
import select
import socket
import statistics
import subprocess
import sys
import time

PERF = pathlib.Path(__file__).resolve().parent
TICK = os.sysconf("SC_CLK_TCK")
FRAMEWORKS = ("ice", "grpc")
# metric -> True when higher is better
METRICS = {"p50_us": False, "p99_us": False, "calls_s": True, "cpu_us_call": False, "rss_mb": False}


def cpu(pid):
    fields = pathlib.Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
    return (int(fields[11]) + int(fields[12])) / TICK


def peak_rss(pid):
    for line in pathlib.Path(f"/proc/{pid}/status").read_text().splitlines():
        if line.startswith("VmHWM"):
            return int(line.split()[1]) / 1024
    return 0.0


def busy():
    """CPU seconds used by the whole machine, without idle time."""
    fields = [int(x) for x in open("/proc/stat").readline().split()[1:9]]
    return (sum(fields) - fields[3] - fields[4]) / TICK


def expect(process, word, timeout):
    """Reads lines until one equals word; returns it, or the last line when word is None."""
    deadline = time.monotonic() + timeout
    while True:
        left = deadline - time.monotonic()
        if left <= 0 or not select.select([process.stdout], [], [], left)[0]:
            raise RuntimeError(f"timed out waiting for {word or 'the result'}")
        line = process.stdout.readline()
        if not line:
            raise RuntimeError(f"process exited before printing {word or 'the result'}")
        line = line.strip()
        if word is None or line == word:
            return line


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def run_once(spec, warmup, row, seconds):
    root = spec.get("root", PERF.parent)

    def argv(side, extra):
        command = [a.format(perf=root / "perf", ice=root) for a in spec[side]]
        return command + [str(x) for x in extra]

    env = dict(os.environ, **{k: v.format(perf=root / "perf", ice=root) for k, v in spec.get("env", {}).items()})
    # An HTTP proxy or inherited JVM options would distort a loopback measurement.
    for name in ("http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY", "JAVA_TOOL_OPTIONS"):
        env.pop(name, None)
    port = free_port()
    common = ["--port", port, "--tls", int(row["tls"]), "--certs", PERF / "certs"]
    log = open(os.environ.get("PERF_LOG", os.devnull), "ab")
    server = subprocess.Popen(argv("server", common), stdout=subprocess.PIPE, stderr=log, env=env, bufsize=0)
    client = None
    try:
        # Unbuffered pipes: select() must see every line.
        expect(server, b"READY", 30)
        client = subprocess.Popen(
            argv(
                "client",
                common
                + ["--payload", row["payload"], "--threads", row["threads"], "--connections", row["connections"]]
                + ["--seconds", seconds, "--warmup", warmup],
            ),
            stdout=subprocess.PIPE,
            stderr=log,
            env=env,
            bufsize=0,
        )
        expect(client, b"START", 60)
        before = cpu(server.pid) + cpu(client.pid)
        others = busy()
        began = time.monotonic()
        expect(client, b"END", 60 + seconds)
        used = cpu(server.pid) + cpu(client.pid) - before
        others = max(0, busy() - others - used) / ((time.monotonic() - began) * os.cpu_count())
        rss = peak_rss(server.pid) + peak_rss(client.pid)
        result = json.loads(expect(client, None, 30))
        client.wait(30)
    finally:
        for p in (client, server):
            if p and p.poll() is None:
                p.kill()
            if p:
                p.wait()
        log.close()
    calls = result["calls"]
    return {
        "p50_us": result["p50_us"],
        "p99_us": result["p99_us"],
        "calls_s": calls / result["elapsed_s"],
        "cpu_us_call": used / calls * 1e6,
        "rss_mb": rss,
        "others": others,
    }


def run_quiet(spec, warmup, row, seconds):
    """Repeats a run that other programs disturbed by using more than 5% of the machine; keeps the quietest."""
    best = None
    for _ in range(4):
        result = run_once(spec, warmup, row, seconds)
        if best is None or result["others"] < best["others"]:
            best = result
        if best["others"] <= 0.05:
            break
        time.sleep(1)
    return best


def verdict(ice, grpc, higher):
    """win or loss only when the medians differ and at least 2 of 3 paired rounds agree; otherwise tie."""
    sign = 1 if higher else -1
    better = sum(sign * (i - g) > 0 for i, g in zip(ice, grpc))
    diff = sign * (statistics.median(ice) - statistics.median(grpc))
    need = len(ice) // 2 + 1
    if diff > 0 and better >= need:
        return "win"
    if diff < 0 and len(ice) - better >= need:
        return "loss"
    return "tie"


def machine():
    model = next(
        (x.split(":", 1)[1].strip() for x in open("/proc/cpuinfo") if x.startswith("model name")), platform.machine()
    )
    virtual = "hypervisor" in open("/proc/cpuinfo").read()
    return {
        "cpu": model,
        "vcpus": os.cpu_count(),
        "arch": platform.machine(),
        "virtual": virtual,
        "kernel": platform.release(),
    }


def label(row):
    n = row["payload"]
    size = f"{n >> 20} MB" if n >= 1 << 20 else f"{n >> 10} KB" if n >= 1024 else f"{n} B"
    return f"{size:>6} {row['threads']}t {row['connections']}c {'tls' if row['tls'] else 'tcp'}"


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("languages", nargs="*", help="default: every language in languages.json")
    p.add_argument("--rounds", type=int, default=3)
    p.add_argument("--seconds", type=float, default=1.0)
    p.add_argument("--quick", action="store_true", help="1 round, no TLS, no 10 MB payload")
    p.add_argument("--only", choices=FRAMEWORKS, help="run one framework, for profiling")
    p.add_argument("--workloads", default=PERF / "workloads.json", type=pathlib.Path)
    p.add_argument("--out", type=pathlib.Path)
    p.add_argument("--check", action="store_true", help="exit with 1 unless Ice wins every cell")
    p.add_argument(
        "--against", type=pathlib.Path, help="compare with Ice in another built source tree instead of gRPC"
    )
    p.add_argument(
        "--tolerance", type=float, default=0.15, help="with --against and --check, the slowdown that fails (0.15 = 15%%)"
    )
    a = p.parse_args()

    # Two benchmarks at once on one machine would measure each other.
    lock = open("/tmp/ice-perf.lock", "w")
    fcntl.flock(lock, fcntl.LOCK_EX)
    subprocess.run([PERF / "certs" / "make-certs.sh"], check=True)
    languages = json.loads((PERF / "languages.json").read_text())
    w = json.loads(a.workloads.read_text())
    rows = [dict(c, payload=s, tls=t) for t in w["tls"] for s in w["payloads"] for c in w["clients"]]
    if a.quick:
        a.rounds = 1
        rows = [r for r in rows if not r["tls"] and r["payload"] < 1 << 20]
    if a.only and a.against:
        p.error("--only and --against exclude each other")
    rival = "base" if a.against else "grpc"
    frameworks = (a.only,) if a.only else ("ice", rival)

    out = {
        "date": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "commit": subprocess.run(
            ["git", "-C", PERF, "rev-parse", "HEAD"], capture_output=True, text=True
        ).stdout.strip(),
        "machine": machine(),
        "rounds": a.rounds,
        "seconds": a.seconds,
        "languages": {},
    }
    failed = lost = False
    for name in a.languages or languages:
        spec = languages[name]
        if a.against:
            spec["base"] = dict(spec["ice"], root=a.against.resolve())
        print(f"\n{name}\n{'row':<20}" + "".join(f"{m:>24}" for m in METRICS), flush=True)
        results = []
        for row in rows:
            samples = {f: [] for f in frameworks}
            error = None
            for n in range(a.rounds):
                # Alternate the order so that neither framework always runs first.
                for f in frameworks if n % 2 == 0 else frameworks[::-1]:
                    try:
                        samples[f].append(run_quiet(spec[f], spec.get("warmup", 1), row, a.seconds))
                    except Exception as e:
                        error = f"{f}: {e}"
            entry = dict(row)
            if error:
                failed = True
                entry["error"] = error
                print(f"{label(row):<20} FAILED {error}", flush=True)
            else:
                text = f"{label(row):<20}"
                entry["others"] = round(max(s["others"] for f in frameworks for s in samples[f]), 3)
                for m, higher in METRICS.items():
                    per = {f: [s[m] for s in samples[f]] for f in frameworks}
                    cell = {f: round(statistics.median(per[f]), 2) for f in frameworks}
                    if len(frameworks) == 2:
                        cell["verdict"] = verdict(per["ice"], per[rival], higher)
                        cell["rounds"] = {f: [round(x, 2) for x in per[f]] for f in frameworks}
                        if a.against:
                            ratio = cell["ice"] / cell[rival] if cell[rival] else 1
                            slower = 1 / ratio if higher and ratio else ratio
                            lost |= cell["verdict"] == "loss" and slower > 1 + a.tolerance
                        else:
                            lost |= cell["verdict"] != "win"
                        mark = {"win": "+", "loss": "-", "tie": "="}[cell["verdict"]]
                        text += f"{cell['ice']:>11.6g}/{cell[rival]:<10.6g}{mark} "
                    else:
                        text += f"{cell[a.only]:>24.6g}"
                    entry[m] = cell
                print(text + (f"  disturbed {entry['others']:.0%}" if entry["others"] > 0.05 else ""), flush=True)
            results.append(entry)
        out["languages"][name] = results
        if len(frameworks) == 2:
            cells = [r[m]["verdict"] for r in results if "error" not in r for m in METRICS]
            print(f"{name}: Ice against {rival} wins {cells.count('win')}, ties {cells.count('tie')}, loses {cells.count('loss')}")
    if a.out:
        a.out.parent.mkdir(parents=True, exist_ok=True)
        a.out.write_text(json.dumps(out, indent=1) + "\n")
    return 1 if failed or (a.check and lost) else 0


if __name__ == "__main__":
    sys.exit(main())
