# Copyright (c) ZeroC, Inc.
"""Starts and measures benchmark processes on this machine or on another one.

bench.py --server runs this file on the server machine over ssh, and exchanges one line of JSON per request with it."""

import json
import os
import pathlib
import platform
import queue
import shlex
import socket
import subprocess
import sys
import tempfile
import threading
import time

from usage import system

PERF = pathlib.Path(__file__).resolve().parent
PORTS = range(20000, 20100)  # what a firewall between the two machines must let through


class Process:
    """A benchmark program, and its CPU time and memory together with those of its descendants."""

    def __init__(self, spec, side, options):
        root = pathlib.Path(spec.get("root", PERF.parent))

        def expand(text):
            return text.format(perf=root / "perf", ice=root)

        command = [expand(a) for a in spec[side]] + [str(x) for x in options]
        if sys.platform == "win32" and pathlib.Path(command[0] + ".exe").exists():
            command[0] += ".exe"
        env = dict(os.environ, **{k: expand(v) for k, v in spec.get("env", {}).items()})
        # An HTTP proxy or inherited JVM options would distort the measurement.
        for name in ("http_proxy", "https_proxy", "HTTP_PROXY", "HTTPS_PROXY", "JAVA_TOOL_OPTIONS"):
            env.pop(name, None)
        self.lines = queue.Queue()
        self.end = None  # the sample taken when the program printed END
        with open(os.environ.get("PERF_LOG", os.devnull), "ab") as log:
            self.process = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=log, env=env, bufsize=0)
        self.reader = threading.Thread(target=self.read, daemon=True)
        self.reader.start()

    def read(self):
        for line in self.process.stdout:
            text = line.decode().strip()
            if text == "END":
                # Measured here and with the program paused, because it prints its result and exits right after this.
                system.pause(self.process.pid)
                try:
                    self.end = self.sample()
                except OSError:
                    pass  # expect() reports it
                finally:
                    system.resume(self.process.pid)
            self.lines.put(text)
        self.lines.put(None)

    def expect(self, word, timeout):
        """Waits for a line that equals word, or for any line when word is None, and returns it."""
        deadline = time.monotonic() + timeout
        while True:
            try:
                line = self.lines.get(timeout=max(0, deadline - time.monotonic()))
            except queue.Empty:
                raise RuntimeError(f"timed out waiting for {word or 'the result'}") from None
            if line is None:
                raise RuntimeError(f"process exited before printing {word or 'the result'}")
            if word is None or line == word:
                return line

    def sample(self):
        return {
            "cpu": system.cpu(self.process.pid),
            "rss": system.peak_rss(self.process.pid),
            "busy": system.busy(),
            "time": time.monotonic(),
            "vcpus": os.cpu_count(),
        }

    def stop(self):
        if self.process.poll() is None:
            system.kill(self.process.pid)
        self.process.wait()
        self.reader.join(5)
        self.process.stdout.close()


def machine():
    model, virtual = system.model()
    return {
        "cpu": model,
        "vcpus": os.cpu_count(),
        "arch": platform.machine(),
        "virtual": virtual,
        "os": platform.system(),
        "kernel": platform.release(),
    }


def commit():
    out = subprocess.run(["git", "-C", str(PERF), "rev-parse", "HEAD"], capture_output=True, text=True)
    return out.stdout.strip()


def hold_lock():
    """Two benchmarks at once on one machine would measure each other. The lock lasts as long as the returned file."""
    if sys.platform == "win32":
        import msvcrt

        lock = open(pathlib.Path(tempfile.gettempdir()) / "ice-perf.lock", "w")
        while True:
            try:
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                return lock
            except OSError:
                time.sleep(1)
    import fcntl

    lock = open("/tmp/ice-perf.lock", "w")
    fcntl.flock(lock, fcntl.LOCK_EX)
    return lock


class LocalHost:
    """Runs the servers on this machine."""

    def __init__(self, address, certs):
        self.address = address
        self.certs = certs
        self.server = None

    def start(self, spec, tls):
        if self.address == "127.0.0.1":
            with socket.socket() as s:
                s.bind((self.address, 0))
                port = s.getsockname()[1]
        else:
            port = next(p for p in PORTS if self.free(p))
        options = ["--port", port, "--tls", int(tls), "--certs", self.certs]
        # Left out for loopback, so that the suite can also run against an older tree with --against.
        if self.address != "127.0.0.1":
            options += ["--host", self.address]
        self.server = Process(spec, "server", options)
        self.server.expect("READY", 30)
        return port

    def free(self, port):
        with socket.socket() as s:
            try:
                s.bind((self.address, port))
            except OSError:
                return False
            return True

    def sample(self):
        return self.server.sample()

    def stop(self):
        if self.server:
            self.server.stop()
            self.server = None

    def close(self):
        self.stop()


class RemoteHost:
    """Runs the servers on another machine, which has the same commit of this source tree, built."""

    def __init__(self, target, directory, python, address, certs):
        self.address = address
        command = f"{python} {shlex.quote(directory)}/perf/servers.py"
        self.ssh = subprocess.Popen(
            [*shlex.split(os.environ.get("PERF_SSH", "ssh")), target, command],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            text=True,
        )
        files = {
            name: (certs / name).read_bytes().hex() for name in ("server.pem", "server.key", "server.p12", "ca.pem")
        }
        hello = self.ask("hello", address=address, certs=files)
        self.machine, self.commit = hello["machine"], hello["commit"]

    def ask(self, request, **arguments):
        self.ssh.stdin.write(json.dumps({"request": request, **arguments}) + "\n")
        self.ssh.stdin.flush()
        line = self.ssh.stdout.readline()
        if not line:
            raise SystemExit("lost the connection to the server machine")
        reply = json.loads(line)
        if "error" in reply:
            raise RuntimeError(f"server machine: {reply['error']}")
        return reply["result"]

    def start(self, spec, tls):
        return self.ask("start", spec=spec, tls=tls)

    def sample(self):
        return self.ask("sample")

    def stop(self):
        self.ask("stop")

    def close(self):
        self.ssh.stdin.close()
        self.ssh.wait(30)


def serve():
    """The server machine's side of RemoteHost. Ends, and stops its server, when the client closes the connection."""
    lock = hold_lock()
    host = None
    with tempfile.TemporaryDirectory() as directory:
        try:
            for line in sys.stdin:
                message = json.loads(line)
                try:
                    result = None
                    match message["request"]:
                        case "hello":
                            for name, data in message["certs"].items():
                                (pathlib.Path(directory) / name).write_bytes(bytes.fromhex(data))
                            host = LocalHost(message["address"], directory)
                            result = {"machine": machine(), "commit": commit()}
                        case "start":
                            result = host.start(message["spec"], message["tls"])
                        case "sample":
                            result = host.sample()
                        case "stop":
                            host.stop()
                    reply = {"result": result}
                except Exception as e:
                    reply = {"error": str(e)}
                print(json.dumps(reply), flush=True)
        finally:
            if host:
                host.close()
            lock.close()


if __name__ == "__main__":
    serve()
