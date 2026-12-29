# Copyright (c) ZeroC, Inc.
import argparse
import json
import threading
import time


def options():
    p = argparse.ArgumentParser()
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int)
    p.add_argument("--tls", type=int, default=0)
    p.add_argument("--certs", default="certs")
    p.add_argument("--payload", type=int, default=0)
    p.add_argument("--threads", type=int, default=1)
    p.add_argument("--connections", type=int, default=1)
    p.add_argument("--seconds", type=float, default=1)
    p.add_argument("--warmup", type=float, default=0.3)
    return p.parse_args()


def run_client(o, call):
    """Closed loop: each thread issues its next call when the previous one returns. call(thread) checks the reply."""
    clock = time.perf_counter
    ready = threading.Barrier(o.threads + 1)
    go = threading.Event()
    stop = 0.0
    samples = [[] for _ in range(o.threads)]
    errors = []

    def work(t):
        try:
            end = clock() + o.warmup
            while True:
                call(t)
                if clock() >= end:
                    break
            mine = samples[t]
            ready.wait()
            go.wait()
            begin = clock()
            while True:
                call(t)
                now = clock()
                mine.append(now - begin)
                begin = now
                if now >= stop:
                    break
        except BaseException as e:
            errors.append(e)
            ready.abort()
            raise

    threads = [threading.Thread(target=work, args=(t,)) for t in range(o.threads)]
    for t in threads:
        t.start()
    ready.wait()
    print("START", flush=True)
    start = clock()
    stop = start + o.seconds
    go.set()
    for t in threads:
        t.join()
    elapsed = clock() - start
    print("END", flush=True)
    if errors:
        raise errors[0]
    s = sorted(x for one in samples for x in one)

    def pct(p):
        return round(s[min(len(s) - 1, int(p * len(s)))] * 1e6, 2)

    print(json.dumps({"calls": len(s), "elapsed_s": elapsed, "p50_us": pct(0.5), "p99_us": pct(0.99)}), flush=True)
