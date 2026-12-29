// Copyright (c) ZeroC, Inc.

#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ice.Internal;

/// <summary>
/// Waits for the readiness of sockets with epoll. The thread pool uses a selector on Linux only: its threads then wait
/// for I/O and read or write the sockets themselves. Without a selector, the .NET runtime waits for I/O with its own
/// threads, and each message goes through two additional threads before it reaches the Ice thread pool.
/// </summary>
internal sealed class Selector
{
    /// <summary>Gets a value indicating whether this platform supports the selector.</summary>
    internal static bool isSupported { get; } =
        OperatingSystem.IsLinux() &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    private const int EPOLL_CLOEXEC = 0x80000;
    private const int EPOLL_CTL_ADD = 1;
    private const int EPOLL_CTL_DEL = 2;
    private const int EPOLL_CTL_MOD = 3;
    private const uint EPOLLIN = 0x1;
    private const uint EPOLLOUT = 0x4;
    private const uint EPOLLERR = 0x8;
    private const uint EPOLLHUP = 0x10;
    private const int EFD_CLOEXEC = 0x80000;
    private const int EFD_NONBLOCK = 0x800;
    private const int EINTR = 4;
    private const int MaxEvents = 64;

    // The kernel packs struct epoll_event on x64 only.
    private static readonly int _eventSize = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 12 : 16;
    private static readonly int _dataOffset = _eventSize - 8;

    // The key is the data we give to epoll: it's never reused, unlike a file descriptor.
    private readonly Dictionary<long, EventHandler> _handlers = [];
    private readonly int _epollFd;
    private readonly int _wakeupFd;
    private long _nextKey = 1; // 0 is the key of _wakeupFd
    private bool _wakeupPending;
    private readonly nint _events;
    private int _eventCount;

    internal Selector()
    {
        _epollFd = epoll_create1(EPOLL_CLOEXEC);
        if (_epollFd == -1)
        {
            throw new SyscallException("epoll_create1 failed.", lastError());
        }
        _wakeupFd = eventfd(0, EFD_CLOEXEC | EFD_NONBLOCK);
        if (_wakeupFd == -1)
        {
            System.Exception error = lastError();
            _ = close(_epollFd);
            throw new SyscallException("eventfd failed.", error);
        }
        _events = Marshal.AllocHGlobal(MaxEvents * _eventSize);
        control(EPOLL_CTL_ADD, _wakeupFd, EPOLLIN, 0);
    }

    // All methods except select must be called with the thread pool mutex locked.

    internal void destroy()
    {
        _ = close(_epollFd);
        _ = close(_wakeupFd);
        Marshal.FreeHGlobal(_events);
    }

    /// <summary>Changes the operations monitored for a handler.</summary>
    internal void update(EventHandler handler, int operations)
    {
        if (operations == handler._selected)
        {
            return;
        }

        if (operations == SocketOperation.None)
        {
            _handlers.Remove(handler._selectorKey);
            control(EPOLL_CTL_DEL, handler._selectorFd, 0, 0);
        }
        else
        {
            uint events = ((operations & SocketOperation.Read) != 0 ? EPOLLIN : 0) |
                ((operations & SocketOperation.Write) != 0 ? EPOLLOUT : 0);

            if (handler._selected == SocketOperation.None)
            {
                handler._selectorKey = _nextKey++;
                control(EPOLL_CTL_ADD, handler._selectorFd, events, handler._selectorKey);
                _handlers.Add(handler._selectorKey, handler);
            }
            else
            {
                control(EPOLL_CTL_MOD, handler._selectorFd, events, handler._selectorKey);
            }
        }
        handler._selected = operations;
    }

    /// <summary>Makes the current or next call to select return.</summary>
    internal void wakeup()
    {
        if (!_wakeupPending)
        {
            _wakeupPending = true;
            ulong value = 1;
            _ = write(_wakeupFd, ref value, sizeof(ulong));
        }
    }

    /// <summary>Waits for I/O. Only one thread at a time can call this method, without the thread pool mutex.</summary>
    /// <returns><see langword="false" /> when the timeout expired.</returns>
    internal bool select(TimeSpan timeout)
    {
        int milliseconds = timeout == Timeout.InfiniteTimeSpan ?
            -1 : (int)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), int.MaxValue);
        _eventCount = epoll_wait(_epollFd, _events, MaxEvents, milliseconds);
        if (_eventCount == -1)
        {
            int error = Marshal.GetLastPInvokeError();
            _eventCount = 0;
            if (error != EINTR)
            {
                throw new SyscallException("epoll_wait failed.", new System.ComponentModel.Win32Exception(error));
            }
            return true;
        }
        return _eventCount > 0;
    }

    /// <summary>Passes each handler that select found ready to the given action.</summary>
    internal void processEvents(Action<EventHandler, int> ready)
    {
        for (int i = 0; i < _eventCount; ++i)
        {
            nint p = _events + (i * _eventSize);
            uint events = (uint)Marshal.ReadInt32(p);
            long key = Marshal.ReadInt64(p, _dataOffset);

            if (key == 0)
            {
                ulong value = 0;
                _ = read(_wakeupFd, ref value, sizeof(ulong));
                _wakeupPending = false;
            }
            else if (_handlers.TryGetValue(key, out EventHandler? handler)) // null if removed since select returned
            {
                int operations = SocketOperation.None;
                if ((events & (EPOLLIN | EPOLLERR | EPOLLHUP)) != 0)
                {
                    operations |= SocketOperation.Read;
                }
                if ((events & (EPOLLOUT | EPOLLERR | EPOLLHUP)) != 0)
                {
                    operations |= SocketOperation.Write;
                }
                operations &= handler._selected;
                if (operations != SocketOperation.None)
                {
                    ready(handler, operations);
                }
            }
        }
        _eventCount = 0;
    }

    private static System.ComponentModel.Win32Exception lastError() => new(Marshal.GetLastPInvokeError());

    [DllImport("libc", SetLastError = true)]
    private static extern int epoll_create1(int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int epoll_ctl(int epfd, int op, int fd, ref byte epollEvent);

    [DllImport("libc", SetLastError = true)]
    private static extern int epoll_wait(int epfd, nint events, int maxevents, int timeout);

    [DllImport("libc", SetLastError = true)]
    private static extern int eventfd(uint initval, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, ref ulong value, nint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, ref ulong value, nint count);

    [DllImport("libc")]
    private static extern int close(int fd);

    private void control(int op, int fd, uint events, long key)
    {
        Span<byte> data = stackalloc byte[16];
        MemoryMarshal.Write(data, events);
        MemoryMarshal.Write(data[_dataOffset..], key);
        if (epoll_ctl(_epollFd, op, fd, ref MemoryMarshal.GetReference(data)) == -1)
        {
            // We always remove a socket from the selector before we close it.
            Debug.Assert(false);
            throw new SyscallException("epoll_ctl failed.", lastError());
        }
    }
}
