# Copyright (c) ZeroC, Inc.
"""CPU time and peak memory of a process with its descendants, and a description of the machine, on Linux, macOS and
Windows."""

import contextlib
import ctypes
import os
import pathlib
import platform
import signal
import subprocess
import sys

TICK = os.sysconf("SC_CLK_TCK") if hasattr(os, "sysconf") else None


def descendants(pid, parents):
    """The process and its live descendants, from an iterable of (pid, parent pid) pairs."""
    children = {}
    for child, parent in parents:
        children.setdefault(parent, []).append(child)
    found = [pid]
    for p in found:
        found += children.get(p, [])
    return found


class System:
    def kill(self, pid):
        """Kills a process and its descendants, children first."""
        for p in reversed(list(self.family(pid))):
            with contextlib.suppress(ProcessLookupError, PermissionError):
                os.kill(p, getattr(signal, "SIGKILL", signal.SIGTERM))  # both end a Windows process at once

    def pause(self, pid):
        if hasattr(signal, "SIGSTOP"):
            with contextlib.suppress(ProcessLookupError):
                os.kill(pid, signal.SIGSTOP)

    def resume(self, pid):
        if hasattr(signal, "SIGCONT"):
            with contextlib.suppress(ProcessLookupError):
                os.kill(pid, signal.SIGCONT)


class Linux(System):
    """Reads /proc."""

    def family(self, pid):
        """The process and its live descendants, with the fields of /proc/<pid>/stat that follow the name."""
        stats = {}
        for entry in os.listdir("/proc"):
            if entry.isdigit():
                try:
                    text = pathlib.Path(f"/proc/{entry}/stat").read_text()
                except OSError:
                    continue  # it has just exited
                stats[int(entry)] = text.rsplit(")", 1)[1].split()
        return {p: stats[p] for p in descendants(pid, ((p, int(f[1])) for p, f in stats.items())) if p in stats}

    def cpu(self, pid):
        """CPU seconds used by a process and its descendants, in user and system mode. Fields 13 and 14 are the time of
        the children that have exited."""
        return sum(int(x) for fields in self.family(pid).values() for x in fields[11:15]) / TICK

    def peak_rss(self, pid):
        """The sum of the peak resident memory of a process and its live descendants, in MB."""
        total = 0
        for p in self.family(pid):
            try:
                status = pathlib.Path(f"/proc/{p}/status").read_text()
            except OSError:
                continue
            peak = [int(line.split()[1]) for line in status.splitlines() if line.startswith("VmHWM")]
            if p == pid and not peak:
                raise OSError(f"process {pid} has exited")
            total += sum(peak)
        return total / 1024

    def busy(self):
        """CPU seconds used by all the processes of the machine: user, nice, system and steal. Leaves out interrupts,
        which are the benchmark's own network traffic when it runs over a network."""
        fields = [int(x) for x in pathlib.Path("/proc/stat").read_text().split("\n", 1)[0].split()[1:9]]
        return (fields[0] + fields[1] + fields[2] + fields[7]) / TICK

    def model(self):
        """The name of the CPU, and whether this is a virtual machine."""
        info = pathlib.Path("/proc/cpuinfo").read_text()
        names = (x.split(":", 1)[1].strip() for x in info.splitlines() if x.startswith("model name"))
        return next(names, platform.machine()), "hypervisor" in info


class Darwin(System):
    """Calls libSystem: macOS has no /proc, and ps rounds CPU time to 10 ms."""

    RUSAGE_INFO_V4 = 4  # <sys/resource.h>
    HOST_CPU_LOAD_INFO = 3  # <mach/host_info.h>

    class RusageInfoV4(ctypes.Structure):
        """struct rusage_info_v4 of <sys/resource.h>, with the names of the fields that are used here."""

        _fields_ = [
            ("uuid", ctypes.c_uint8 * 16),
            ("user_time", ctypes.c_uint64),
            ("system_time", ctypes.c_uint64),
            ("unused1", ctypes.c_uint64 * 8),
            ("child_user_time", ctypes.c_uint64),
            ("child_system_time", ctypes.c_uint64),
            ("unused2", ctypes.c_uint64 * 16),
            ("lifetime_max_phys_footprint", ctypes.c_uint64),
            ("unused3", ctypes.c_uint64 * 6),
        ]

    def __init__(self):
        self.lib = ctypes.CDLL("/usr/lib/libSystem.B.dylib", use_errno=True)
        self.lib.mach_host_self.restype = ctypes.c_uint32
        timebase = (ctypes.c_uint32 * 2)()
        self.lib.mach_timebase_info(timebase)
        self.tick = timebase[0] / timebase[1] / 1e9  # seconds in a unit of mach time

    def usage(self, pid):
        info = self.RusageInfoV4()
        if self.lib.proc_pid_rusage(ctypes.c_int(pid), self.RUSAGE_INFO_V4, ctypes.byref(info)) != 0:
            raise OSError(ctypes.get_errno(), f"proc_pid_rusage failed for process {pid}")
        return info

    def family(self, pid):
        out = subprocess.run(["ps", "-Ao", "pid=,ppid="], capture_output=True, text=True, check=True).stdout
        return descendants(pid, (tuple(map(int, line.split())) for line in out.splitlines()))

    def usages(self, pid):
        for p in self.family(pid):
            try:
                yield self.usage(p)
            except OSError:
                if p == pid:
                    raise  # a descendant may have just exited, but not the program itself

    def cpu(self, pid):
        times = (u.user_time + u.system_time + u.child_user_time + u.child_system_time for u in self.usages(pid))
        return sum(times) * self.tick

    def peak_rss(self, pid):
        """macOS keeps no peak resident size of a running process; this is its peak footprint, which leaves out
        memory shared with other processes, such as the system libraries."""
        return sum(u.lifetime_max_phys_footprint for u in self.usages(pid)) / (1 << 20)

    def busy(self):
        ticks = (ctypes.c_uint32 * 4)()  # user, system, idle, nice
        count = ctypes.c_uint32(4)
        host = ctypes.c_uint32(self.lib.mach_host_self())
        if self.lib.host_statistics(host, self.HOST_CPU_LOAD_INFO, ticks, ctypes.byref(count)) != 0:
            raise OSError("host_statistics failed")
        return (ticks[0] + ticks[1] + ticks[3]) / TICK

    def model(self):
        def sysctl(name):
            return subprocess.run(["sysctl", "-n", name], capture_output=True, text=True).stdout.strip()

        return sysctl("machdep.cpu.brand_string") or platform.machine(), sysctl("kern.hv_vmm_present") == "1"


class Windows(System):
    """Calls kernel32."""

    QUERY = 0x1000  # PROCESS_QUERY_LIMITED_INFORMATION
    SNAPPROCESS = 2

    class Entry(ctypes.Structure):
        """PROCESSENTRY32W"""

        _fields_ = [
            ("size", ctypes.c_uint32),
            ("usage", ctypes.c_uint32),
            ("pid", ctypes.c_uint32),
            ("heap", ctypes.c_size_t),
            ("module", ctypes.c_uint32),
            ("threads", ctypes.c_uint32),
            ("parent", ctypes.c_uint32),
            ("priority", ctypes.c_int32),
            ("flags", ctypes.c_uint32),
            ("name", ctypes.c_wchar * 260),
        ]

    class Memory(ctypes.Structure):
        """PROCESS_MEMORY_COUNTERS"""

        _fields_ = [("size", ctypes.c_uint32), ("faults", ctypes.c_uint32), ("peak", ctypes.c_size_t)] + [
            (f"unused{i}", ctypes.c_size_t) for i in range(7)
        ]

    def __init__(self):
        self.lib = ctypes.WinDLL("kernel32", use_last_error=True)
        self.lib.OpenProcess.restype = ctypes.c_void_p
        self.lib.CreateToolhelp32Snapshot.restype = ctypes.c_void_p

    def family(self, pid):
        snapshot = ctypes.c_void_p(self.lib.CreateToolhelp32Snapshot(self.SNAPPROCESS, 0))
        entry = self.Entry(size=ctypes.sizeof(self.Entry))
        parents = []
        more = self.lib.Process32FirstW(snapshot, ctypes.byref(entry))
        while more:
            parents.append((entry.pid, entry.parent))
            more = self.lib.Process32NextW(snapshot, ctypes.byref(entry))
        self.lib.CloseHandle(snapshot)
        return descendants(pid, ((p, parent) for p, parent in parents if p != parent))

    @contextlib.contextmanager
    def open(self, pid):
        handle = ctypes.c_void_p(self.lib.OpenProcess(self.QUERY, False, pid))
        if not handle:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            yield handle
        finally:
            self.lib.CloseHandle(handle)

    def cpu(self, pid):
        total = 0
        for p in self.family(pid):
            with self.open(p) as handle:
                created, exited, kernel, user = (ctypes.c_uint64() for _ in range(4))
                self.lib.GetProcessTimes(handle, *map(ctypes.byref, (created, exited, kernel, user)))
                total += kernel.value + user.value
        return total / 1e7

    def peak_rss(self, pid):
        total = 0
        for p in self.family(pid):
            with self.open(p) as handle:
                memory = self.Memory(size=ctypes.sizeof(self.Memory))
                self.lib.K32GetProcessMemoryInfo(handle, ctypes.byref(memory), memory.size)
                total += memory.peak
        return total / (1 << 20)

    def busy(self):
        idle, kernel, user = (ctypes.c_uint64() for _ in range(3))
        self.lib.GetSystemTimes(*map(ctypes.byref, (idle, kernel, user)))
        return (kernel.value + user.value - idle.value) / 1e7  # the kernel time includes the idle time

    def model(self):
        def cim(query):
            command = ["powershell", "-NoProfile", "-Command", query]
            return subprocess.run(command, capture_output=True, text=True).stdout.strip()

        name = cim("(Get-CimInstance Win32_Processor | Select-Object -First 1).Name")
        return name or platform.processor(), "Virtual" in cim("(Get-CimInstance Win32_ComputerSystem).Model")


system = {"darwin": Darwin, "win32": Windows}.get(sys.platform, Linux)()
