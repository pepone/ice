// Copyright (c) ZeroC, Inc.

#nullable enable

using System.Diagnostics;
using System.Net.Sockets;

namespace Ice.Internal;

#pragma warning disable CA1001 // _readTimer and _writeTimer are disposed by destroy.
internal sealed class IdleTimeoutTransceiverDecorator : Transceiver
#pragma warning restore CA1001
{
    private readonly Transceiver _decoratee;
    private readonly TimeSpan _idleTimeout;
    private readonly System.Threading.Timer? _readTimer;
    private readonly System.Threading.Timer _writeTimer;

    // Changing a timer on each read and write would be expensive. Instead, we only record when each timer must expire,
    // and a timer that expires too early reschedules itself. The times are in milliseconds (Environment.TickCount64).
    private readonly long _idleTimeoutMilliseconds;
    private long _readDeadline = long.MaxValue; // MaxValue means disabled.
    private long _writeDeadline = long.MaxValue;
    private volatile bool _writeTimerScheduled;
    private readonly object _timerMutex = new(); // Protects the timers against a change after close.
    private bool _closed;

    // Called by ConnectionI with its mutex locked.
    internal bool idleCheckEnabled { get; private set; }

    public override string ToString() => _decoratee.ToString()!;

    public EndpointI? bind() => _decoratee.bind();

    public void checkSendSize(Buffer buf) => _decoratee.checkSendSize(buf);

    public void close()
    {
        disableIdleCheck();
        cancelTimers();
        _decoratee.close();
    }

    public int closing(bool initiator, LocalException ex) => _decoratee.closing(initiator, ex);

    public void destroy()
    {
        disableIdleCheck();
        cancelTimers();
        _decoratee.destroy();
        _readTimer?.Dispose();
        _writeTimer.Dispose();
    }

    public Socket fd() => _decoratee.fd();

    public bool enableSelector(Action ready) => _decoratee.enableSelector(ready);

    public void finishRead(Buffer buf)
    {
        if (idleCheckEnabled)
        {
            // We don't want the idle check to run while we're reading, so we reschedule it before reading.
            rescheduleReadTimer();
        }
        _decoratee.finishRead(buf);
    }

    // We call write after finishWrite, so no need to do anything here.
    public void finishWrite(Buffer buf) => _decoratee.finishWrite(buf);

    public ConnectionInfo getInfo(bool incoming, string adapterName, string connectionId) =>
        _decoratee.getInfo(incoming, adapterName, connectionId);

    public int initialize(Buffer readBuffer, Buffer writeBuffer, ref bool hasMoreData) =>
        _decoratee.initialize(readBuffer, writeBuffer, ref hasMoreData);

    public string protocol() => _decoratee.protocol();

    public int read(Buffer buf, ref bool hasMoreData)
    {
        // We don't want the idle check to run while we're reading, so we reschedule it before reading.
        if (idleCheckEnabled)
        {
            rescheduleReadTimer();
        }
        return _decoratee.read(buf, ref hasMoreData);
    }

    public void setBufferSize(int rcvSize, int sndSize) => _decoratee.setBufferSize(rcvSize, sndSize);

    // We always call finishRead or read to actually read the data.
    public bool startRead(Buffer buf, AsyncCallback callback, object state) =>
        _decoratee.startRead(buf, callback, state);

    // startWrite is called right after write returns SocketOperationWrite. The logic in write is sufficient.
    public bool startWrite(Buffer buf, AsyncCallback callback, object state, out bool messageWritten) =>
        _decoratee.startWrite(buf, callback, state, out messageWritten);

    public string toDetailedString() => _decoratee.toDetailedString();

    public int write(Buffer buf)
    {
        // No heartbeat while we're writing.
        Volatile.Write(ref _writeDeadline, long.MaxValue);
        int op = _decoratee.write(buf);
        if (op == SocketOperation.None) // write completed
        {
            rescheduleWriteTimer();
        }
        return op;
    }

    internal IdleTimeoutTransceiverDecorator(
        Transceiver decoratee,
        ConnectionI connection,
        TimeSpan idleTimeout,
        bool enableIdleCheck)
    {
        Debug.Assert(idleTimeout > TimeSpan.Zero);

        _decoratee = decoratee;
        _idleTimeout = idleTimeout;
        _idleTimeoutMilliseconds = (long)idleTimeout.TotalMilliseconds;

        if (enableIdleCheck)
        {
            _readTimer = new System.Threading.Timer(_ => readTimerExpired(connection));

            // idleCheckEnabled remains false for now. ConnectionI calls enableIdleCheck() when it becomes Active to
            // schedule the first idle check and set idleCheckEnabled to true.
            // We don't want the idle check to start when a client connection is waiting for the initial
            // ValidateConnection message or when a server connection is in its initial StateHolding state.
        }
        _writeTimer = new System.Threading.Timer(_ => writeTimerExpired(connection));
    }

    internal void enableIdleCheck()
    {
        if (!idleCheckEnabled && _readTimer is not null)
        {
            rescheduleReadTimer();
            schedule(_readTimer, _idleTimeoutMilliseconds);
            idleCheckEnabled = true;
        }
    }

    internal void disableIdleCheck()
    {
        if (idleCheckEnabled && _readTimer is not null)
        {
            Volatile.Write(ref _readDeadline, long.MaxValue);
            schedule(_readTimer, Timeout.Infinite);
            idleCheckEnabled = false;
        }
    }

    internal void scheduleHeartbeat() => rescheduleWriteTimer();

    private void rescheduleReadTimer() =>
        Volatile.Write(ref _readDeadline, Environment.TickCount64 + _idleTimeoutMilliseconds);

    private void rescheduleWriteTimer()
    {
        // Called with the connection mutex locked.
        long delay = _idleTimeoutMilliseconds / 2;
        Volatile.Write(ref _writeDeadline, Environment.TickCount64 + delay);
        if (!_writeTimerScheduled)
        {
            _writeTimerScheduled = true;
            schedule(_writeTimer, delay);
        }
    }

    private void cancelTimers()
    {
        lock (_timerMutex)
        {
            _closed = true;
            _readTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _writeTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void schedule(System.Threading.Timer timer, long delay)
    {
        lock (_timerMutex)
        {
            if (!_closed)
            {
                timer.Change(delay, Timeout.Infinite);
            }
        }
    }

    private void readTimerExpired(ConnectionI connection)
    {
        lock (_timerMutex)
        {
            long deadline = Volatile.Read(ref _readDeadline);
            if (_closed || deadline == long.MaxValue)
            {
                return;
            }
            long delay = deadline - Environment.TickCount64;
            if (delay > 0)
            {
                _readTimer!.Change(delay, Timeout.Infinite);
                return;
            }
        }
        connection.idleCheck(_idleTimeout);
    }

    private void writeTimerExpired(ConnectionI connection)
    {
        lock (_timerMutex)
        {
            if (_closed)
            {
                return;
            }
            long deadline = Volatile.Read(ref _writeDeadline);
            long delay = deadline == long.MaxValue ?
                _idleTimeoutMilliseconds / 2 : deadline - Environment.TickCount64;
            if (delay > 0)
            {
                _writeTimer.Change(delay, Timeout.Infinite);
                return;
            }
        }

        // Sending the heartbeat schedules the timer again. When sendHeartbeat doesn't send a heartbeat because there is
        // already an outstanding write, the completion of this write schedules the timer.
        _writeTimerScheduled = false;
        connection.sendHeartbeat();
    }
}
