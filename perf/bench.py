#!/usr/bin/env python3
# Copyright (c) ZeroC, Inc.
"""Runs the Ice and gRPC echo programs of each language and compares them. See README.md."""

import argparse
import json
import os
import pathlib
import re
import statistics
import subprocess
import sys
import time

from servers import LocalHost, Process, RemoteHost, commit, hold_lock, machine

PERF = pathlib.Path(__file__).resolve().parent
FRAMEWORKS = ("ice", "grpc")
# metric -> True when higher is better
METRICS = {"p50_us": False, "p99_us": False, "calls_s": True, "cpu_us_call": False, "rss_mb": False}


class ExitedEarly(RuntimeError):
    """The client exited in the short time between its last output and the measurement of its CPU time and memory."""


def run_once(host, spec, warmup, row, seconds):
    client = None
    try:
        port = host.start(spec, row["tls"])
        options = ["--port", port, "--tls", int(row["tls"]), "--certs", PERF / "certs"]
        if host.address != "127.0.0.1":
            options += ["--host", host.address]
        options += ["--payload", row["payload"], "--threads", row["threads"], "--connections", row["connections"]]
        client = Process(spec, "client", options + ["--seconds", seconds, "--warmup", warmup])
        client.expect("START", 60)
        server, mine = host.sample(), client.sample()
        client.expect("END", 60 + seconds)
        server_end, mine_end = host.sample(), client.end
        if not mine_end:
            raise ExitedEarly("the client exited before it could be measured")
        result = json.loads(client.expect(None, 30))
    finally:
        if client:
            client.stop()
        host.stop()
    server_cpu = server_end["cpu"] - server["cpu"]
    client_cpu = mine_end["cpu"] - mine["cpu"]

    def others(begin, end, used):
        """The share of a machine that other programs used."""
        return max(0, end["busy"] - begin["busy"] - used) / ((end["time"] - begin["time"]) * end["vcpus"])

    if host.remote:
        disturbed = max(others(server, server_end, server_cpu), others(mine, mine_end, client_cpu))
    else:
        disturbed = others(mine, mine_end, server_cpu + client_cpu)
    calls = result["calls"]
    return {
        "p50_us": result["p50_us"],
        "p99_us": result["p99_us"],
        "calls_s": calls / result["elapsed_s"],
        "cpu_us_call": (server_cpu + client_cpu) / calls * 1e6,
        "rss_mb": server_end["rss"] + mine_end["rss"],
        "others": disturbed,
    }


def run_quiet(host, spec, warmup, row, seconds):
    """Repeats a run that other programs disturbed by using more than 5% of the machine, and keeps the quietest. Also
    repeats a run whose client could not be measured."""
    best = None
    for attempt in range(4):
        try:
            result = run_once(host, spec, warmup, row, seconds)
        except ExitedEarly:
            if attempt == 3 and best is None:
                raise
            continue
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


def ping(address):
    """The median round trip of 20 pings in microseconds, or None where ping is missing or blocked."""
    out = subprocess.run(
        ["ping", "-n" if sys.platform == "win32" else "-c", "20", address], capture_output=True, text=True
    )
    times = [float(x) for x in re.findall(r"time[=<]([\d.]+)", out.stdout)]
    return round(statistics.median(times) * 1000) if times else None


def label(row):
    n = row["payload"]
    size = f"{n >> 20} MB" if n >= 1 << 20 else f"{n >> 10} KB" if n >= 1024 else f"{n} B"
    return f"{size:>6} {row['threads']}t {row['connections']}c {'tls' if row['tls'] else 'tcp'}"


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("languages", nargs="*", help="default: every language in languages.json")
    p.add_argument("--rounds", type=int, help="default: 3, or 1 with --quick")
    p.add_argument("--seconds", type=float, default=1.0)
    p.add_argument("--quick", action="store_true", help="1 round, no TLS, no 10 MB payload")
    p.add_argument("--only", choices=FRAMEWORKS, help="run one framework, for profiling")
    p.add_argument("--workloads", default=PERF / "workloads.json", type=pathlib.Path)
    p.add_argument("--out", type=pathlib.Path)
    p.add_argument("--check", action="store_true", help="exit with 1 unless Ice wins every cell")
    p.add_argument("--against", type=pathlib.Path, help="compare with Ice in another built source tree instead of gRPC")
    p.add_argument(
        "--tolerance",
        type=float,
        default=0.15,
        help="with --against and --check, the slowdown that fails (0.15 = 15%%)",
    )
    p.add_argument("--server", metavar="[USER@]HOST", help="run the servers on this machine, reached with ssh")
    p.add_argument("--server-dir", default="ice", help="with --server, the source tree there (default: ~/ice)")
    p.add_argument("--server-python", default="python3", help="with --server, Python 3.12 or later there")
    p.add_argument("--server-address", help="with --server, the address that clients connect to (default: HOST)")
    a = p.parse_args()

    if a.server and not a.server_address:
        a.server_address = a.server.rsplit("@", 1)[-1]
    if a.server and a.against:
        p.error("--server and --against exclude each other")
    certs = PERF / "certs"
    make_certs = [str(certs / "make-certs.sh")] + ([a.server_address] if a.server else [])
    lock = hold_lock()
    subprocess.run(["sh", *make_certs], check=True)
    if a.server:
        host = RemoteHost(a.server, a.server_dir, a.server_python, a.server_address, certs)
        host.remote = True
        if host.commit != commit():
            p.error(f"the server machine has commit {host.commit[:10]}, this one {commit()[:10]}")
    else:
        host = LocalHost("127.0.0.1", certs)
        host.remote = False
    languages = json.loads((PERF / "languages.json").read_text())
    w = json.loads(a.workloads.read_text())
    rows = [dict(c, payload=s, tls=t) for t in w["tls"] for s in w["payloads"] for c in w["clients"]]
    rounds = a.rounds or (1 if a.quick else 3)
    if a.quick:
        rows = [r for r in rows if not r["tls"] and r["payload"] < 1 << 20]
    if a.only and a.against:
        p.error("--only and --against exclude each other")
    rival = "base" if a.against else "grpc"
    frameworks = (a.only,) if a.only else ("ice", rival)

    out = {
        "date": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "commit": commit(),
        "machine": machine(),
        "rounds": rounds,
        "seconds": a.seconds,
        "languages": {},
    }
    if host.remote:
        out["server_machine"] = host.machine
        out["ping_us"] = ping(host.address)
    failed = lost = False
    for name in a.languages or languages:
        spec = languages[name]
        if a.against:
            spec["base"] = dict(spec["ice"], root=str(a.against.resolve()))
        needs = {spec[f]["platform"] for f in frameworks if "platform" in spec[f]} - {sys.platform}
        if needs:
            print(f"\n{name}: skipped, runs on {', '.join(needs)} only", flush=True)
            continue
        print(f"\n{name}\n{'row':<20}" + "".join(f"{m:>24}" for m in METRICS), flush=True)
        results = []
        for row in rows:
            samples = {f: [] for f in frameworks}
            error = None
            for n in range(rounds):
                # Alternate the order so that neither framework always runs first.
                for f in frameworks if n % 2 == 0 else frameworks[::-1]:
                    try:
                        samples[f].append(run_quiet(host, spec[f], spec.get("warmup", 1), row, a.seconds))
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
            print(
                f"{name}: Ice against {rival} wins {cells.count('win')}, ties {cells.count('tie')}, loses {cells.count('loss')}"
            )
    host.close()
    lock.close()
    if a.out:
        a.out.parent.mkdir(parents=True, exist_ok=True)
        a.out.write_text(json.dumps(out, indent=1) + "\n")
    return 1 if failed or (a.check and lost) else 0


if __name__ == "__main__":
    sys.exit(main())
