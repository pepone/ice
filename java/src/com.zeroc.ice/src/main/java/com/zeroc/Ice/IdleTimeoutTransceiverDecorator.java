// Copyright (c) ZeroC, Inc.

package com.zeroc.Ice;

import java.nio.channels.SelectableChannel;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

/**
 * Decorates Transceiver to send heartbeats and optionally detect when no byte is received/read for a while.
 * This decorator must not be applied on UDP connections.
 */
final class IdleTimeoutTransceiverDecorator implements Transceiver {
    private final Transceiver _decoratee;
    private final ConnectionI _connection;
    private final long _idleTimeoutNanos;
    private final ScheduledExecutorService _scheduledExecutorService;

    // Protected by ConnectionI's mutex.
    private boolean _idleCheckEnabled;

    private final Runnable _idleCheck;
    private final Runnable _sendHeartbeat;

    // All calls to a transceiver are serialized by the parent ConnectionI's lock.
    //
    // A read or write only records the time: this is much cheaper than rescheduling a timer task. When a task runs
    // before its deadline because there was a read or write in the meantime, it reschedules itself for the time that
    // remains.
    private ScheduledFuture<?> _readTimerFuture;
    private ScheduledFuture<?> _writeTimerFuture;
    private long _lastReadTime;
    private long _lastWriteTime;

    // True while a write is not completed. There is no need for a heartbeat during this time.
    private boolean _writing;

    @Override
    public SelectableChannel fd() {
        return _decoratee.fd();
    }

    @Override
    public void setReadyCallback(ReadyCallback callback) {
        _decoratee.setReadyCallback(callback);
    }

    @Override
    public int initialize(Buffer readBuffer, Buffer writeBuffer) {
        return _decoratee.initialize(readBuffer, writeBuffer);
    }

    @Override
    public int closing(boolean initiator, LocalException ex) {
        return _decoratee.closing(initiator, ex);
    }

    @Override
    public void close() {
        disableIdleCheck();
        cancelWriteTimer();
        _decoratee.close();
    }

    @Override
    public EndpointI bind() {
        return _decoratee.bind();
    }

    @Override
    public int write(Buffer buf) {
        _writing = true;
        int op = _decoratee.write(buf);
        if (op == SocketOperation.None) { // write completed
            _writing = false;
            rescheduleWriteTimer();
        }
        return op;
    }

    @Override
    public int read(Buffer buf) {
        if (_idleCheckEnabled) {
            // We don't want the idle check to run while we're reading, so we postpone it before reading.
            _lastReadTime = System.nanoTime();
        }
        return _decoratee.read(buf);
    }

    @Override
    public String protocol() {
        return _decoratee.protocol();
    }

    @Override
    public String toString() {
        return _decoratee.toString();
    }

    @Override
    public String toDetailedString() {
        return _decoratee.toDetailedString();
    }

    @Override
    public ConnectionInfo getInfo(boolean incoming, String adapterName, String connectionId) {
        return _decoratee.getInfo(incoming, adapterName, connectionId);
    }

    @Override
    public void checkSendSize(Buffer buf) {
        _decoratee.checkSendSize(buf);
    }

    @Override
    public void setBufferSize(int rcvSize, int sndSize) {
        _decoratee.setBufferSize(rcvSize, sndSize);
    }

    IdleTimeoutTransceiverDecorator(
            Transceiver decoratee,
            ConnectionI connection,
            int idleTimeout,
            boolean enableIdleCheck,
            ScheduledExecutorService scheduledExecutorService) {
        _decoratee = decoratee;
        _connection = connection;
        _idleTimeoutNanos = TimeUnit.SECONDS.toNanos(idleTimeout);
        _scheduledExecutorService = scheduledExecutorService;

        _idleCheck = enableIdleCheck ? () -> connection.idleCheck(idleTimeout) : null;
        _sendHeartbeat = () -> connection.sendHeartbeat();
    }

    boolean isIdleCheckEnabled() {
        return _idleCheckEnabled;
    }

    void enableIdleCheck() {
        if (!_idleCheckEnabled && _idleCheck != null) {
            rescheduleReadTimer();
            _idleCheckEnabled = true;
        }
    }

    void disableIdleCheck() {
        if (_idleCheckEnabled && _idleCheck != null) {
            cancelReadTimer();
            _idleCheckEnabled = false;
        }
    }

    void scheduleHeartbeat() {
        // Reschedule because the connection establishment may have already written to the
        // connection and scheduled a heartbeat.
        rescheduleWriteTimer();
    }

    private void cancelReadTimer() {
        if (_readTimerFuture != null) {
            _readTimerFuture.cancel(false);
            _readTimerFuture = null;
        }
    }

    private void cancelWriteTimer() {
        if (_writeTimerFuture != null) {
            _writeTimerFuture.cancel(false);
            _writeTimerFuture = null;
        }
    }

    private void rescheduleReadTimer() {
        if (_idleCheck != null) {
            cancelReadTimer();
            _lastReadTime = System.nanoTime();
            scheduleReadTimer(_idleTimeoutNanos);
        }
    }

    private void rescheduleWriteTimer() {
        _lastWriteTime = System.nanoTime();
        if (_writeTimerFuture == null) {
            scheduleWriteTimer(_idleTimeoutNanos / 2);
        }
        // else the scheduled task takes the new time into account.
    }

    private void scheduleReadTimer(long delay) {
        // The task checks that it's still the current task, since cancel doesn't stop a task that has already started.
        var task = new TimerTask() {
            @Override
            void runLocked() {
                if (_readTimerFuture == future) {
                    long remaining = _idleTimeoutNanos - (System.nanoTime() - _lastReadTime);
                    if (remaining > 0) {
                        scheduleReadTimer(remaining);
                    } else {
                        _idleCheck.run();
                    }
                }
            }
        };
        task.future = _scheduledExecutorService.schedule(task, delay, TimeUnit.NANOSECONDS);
        _readTimerFuture = task.future;
    }

    private void scheduleWriteTimer(long delay) {
        var task = new TimerTask() {
            @Override
            void runLocked() {
                if (_writeTimerFuture == future) {
                    _writeTimerFuture = null;
                    if (!_writing) {
                        long remaining = _idleTimeoutNanos / 2 - (System.nanoTime() - _lastWriteTime);
                        if (remaining > 0) {
                            scheduleWriteTimer(remaining);
                        } else {
                            _sendHeartbeat.run();
                        }
                    }
                    // else the completion of this write schedules a new task.
                }
            }
        };
        task.future = _scheduledExecutorService.schedule(task, delay, TimeUnit.NANOSECONDS);
        _writeTimerFuture = task.future;
    }

    /** A timer task that runs with the connection locked. */
    private abstract class TimerTask implements Runnable {
        ScheduledFuture<?> future; // Set with the connection locked.

        abstract void runLocked();

        @Override
        public void run() {
            synchronized (_connection) {
                runLocked();
            }
        }
    }
}
