// Copyright (c) ZeroC, Inc.

export class IdleTimeoutTransceiverDecorator {
    constructor(decoratee, connection, timer, idleTimeout, enableIdleCheck) {
        console.assert(idleTimeout > 0);

        this._decoratee = decoratee;
        this._idleTimeoutMs = idleTimeout * 1000;
        this._timer = timer;
        this._connection = connection;

        // _idleCheckEnabled is initially enableIdleCheck (by default, true) unlike C++/C#/Java.
        // Since JS supports only client connections, we know the connection will read at a minimum the initial
        // ValidateConnection message, and this reading will start or reset the read timer.
        this._idleCheckEnabled = enableIdleCheck;

        // Every message reschedules these timers. It's much cheaper to only remember the time of the last read or
        // write, and to let the timer that fires too early reschedule itself for the remaining time.
        this._readTimerToken = undefined;
        this._lastReadTime = 0;
        this._writeTimerToken = undefined;
        this._lastWriteTime = 0;
        this._writePending = false;
    }

    setCallbacks(connectedCallback, bytesAvailableCallback, bytesWrittenCallback) {
        this._decoratee.setCallbacks(connectedCallback, bytesAvailableCallback, bytesWrittenCallback);
    }

    initialize(readBuffer, writeBuffer) {
        return this._decoratee.initialize(readBuffer, writeBuffer);
    }

    register() {
        this._decoratee.register();
    }

    unregister() {
        this._decoratee.unregister();
    }

    close() {
        this.cancelReadTimer();
        this.cancelWriteTimer();
        this._decoratee.close();
    }

    destroy() {
        this._decoratee.destroy();
    }

    write(buffer) {
        this._writePending = true; // no heartbeat while writing
        const completed = this._decoratee.write(buffer);
        if (completed) {
            // write completed
            this.rescheduleWriteTimer();
        }
        return completed;
    }

    read(buf, moreData) {
        // We don't want the idle check to run while we're reading, so we reschedule it before reading.
        this.rescheduleReadTimer();
        return this._decoratee.read(buf, moreData);
    }

    type() {
        return this._decoratee.type();
    }

    getInfo(adapterName, connectionId) {
        return this._decoratee.getInfo(adapterName, connectionId);
    }

    toString() {
        return this._decoratee.toString();
    }

    get hasPendingWrite() {
        return this._decoratee.hasPendingWrite;
    }

    scheduleHeartbeat() {
        // Reschedule because the connection establishment may have already written to the connection and scheduled a
        // heartbeat.
        this.rescheduleWriteTimer();
    }

    cancelReadTimer() {
        if (this._readTimerToken !== undefined) {
            this._timer.cancel(this._readTimerToken);
            this._readTimerToken = undefined;
        }
    }

    cancelWriteTimer() {
        if (this._writeTimerToken !== undefined) {
            this._timer.cancel(this._writeTimerToken);
            this._writeTimerToken = undefined;
        }
    }

    rescheduleReadTimer() {
        if (this._idleCheckEnabled) {
            this._lastReadTime = performance.now();
            if (this._readTimerToken === undefined) {
                this.scheduleReadTimer(this._idleTimeoutMs);
            }
        }
    }

    scheduleReadTimer(delay) {
        this._readTimerToken = this._timer.schedule(() => {
            this._readTimerToken = undefined;
            const remaining = this._lastReadTime + this._idleTimeoutMs - performance.now();
            if (remaining >= 1) {
                this.scheduleReadTimer(remaining);
            } else {
                this._connection.idleCheck(this._idleTimeoutMs / 1000);
            }
        }, delay);
    }

    rescheduleWriteTimer() {
        this._writePending = false;
        this._lastWriteTime = performance.now();
        if (this._writeTimerToken === undefined) {
            this.scheduleWriteTimer(this._idleTimeoutMs / 2);
        }
    }

    scheduleWriteTimer(delay) {
        this._writeTimerToken = this._timer.schedule(() => {
            this._writeTimerToken = undefined;
            if (this._writePending) {
                return; // The completion of this write schedules the next heartbeat.
            }
            const remaining = this._lastWriteTime + this._idleTimeoutMs / 2 - performance.now();
            if (remaining >= 1) {
                this.scheduleWriteTimer(remaining);
            } else {
                this._connection.sendHeartbeat();
            }
        }, delay);
    }
}
