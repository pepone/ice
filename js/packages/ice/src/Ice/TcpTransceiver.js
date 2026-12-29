// Copyright (c) ZeroC, Inc.

import { TCPConnectionInfo } from "./Connection.js";
import { SocketOperation } from "./SocketOperation.js";
import { Timer } from "./Timer.js";
import {
    ConnectionLostException,
    ConnectionRefusedException,
    ConnectFailedException,
    InitializationException,
    SocketException,
} from "./LocalExceptions.js";

import net from "net";

// The size of the buffer used to read from the socket.
const readBufferSize = 64 * 1024;

// Writes of this size or more are not delayed.
const largeWriteSize = 16 * 1024;

const StateNeedConnect = 0;
const StateConnectPending = 1;
const StateConnected = 2;

class TcpTransceiver {
    constructor(instance, addr, sourceAddr) {
        if (addr == null || addr.host === undefined || addr.port === undefined) {
            throw new InitializationException("invalid address provided to TcpTransceiver constructor");
        }
        this._logger = instance.logger();
        // Small messages are read through _readBuffer; most of a large message is read directly into its own buffer.
        this._readBuffer = null;
        this._available = null; // The bytes received but not yet returned by read.
        this._directBuffer = null; // The Ice buffer waiting for a large number of bytes.
        this._directView = null; // The part of _directBuffer given to the socket.
        this._directBytes = 0; // The number of bytes received in _directView.
        this._corked = false;

        this._fd = null;
        this._addr = addr;
        this._sourceAddr = sourceAddr;
        this._desc = "local address = <not connected>\nremote address = " + addressToString(this._addr);
        this._state = StateNeedConnect;
        this._registered = false;
        this._exception = null;
    }

    setCallbacks(connectedCallback, bytesAvailableCallback, bytesWrittenCallback) {
        this._connectedCallback = connectedCallback;
        this._bytesAvailableCallback = bytesAvailableCallback;
        this._bytesWrittenCallback = bytesWrittenCallback;
    }

    //
    // Returns SocketOperation.None when initialization is complete.
    //
    initialize() {
        if (this._exception) {
            throw this._exception;
        }
        if (this._state === StateNeedConnect) {
            this._state = StateConnectPending;
            this._readBuffer = Buffer.allocUnsafeSlow(readBufferSize);
            try {
                this._fd = this.createSocket({
                    port: this._addr.port,
                    host: this._addr.host,
                    localAddress: this._sourceAddr,
                    noDelay: true,
                    onread: {
                        buffer: () => this.nextReadBuffer(),
                        callback: (bytesRead, buf) => this.socketBytesAvailable(bytesRead, buf),
                    },
                });
            } catch (err) {
                this._exception = this.translateError(err);
                throw this._exception;
            }

            // The error callback can be triggered from the socket write(). We don't want it to be dispatched right
            // away from within the write() so we delay the call with setImmediate. We do the same for close as a
            // precaution.
            this._fd.on("close", hadError => Timer.setImmediate(() => this.socketClosed(hadError)));
            this._fd.on("error", err => Timer.setImmediate(() => this.socketError(err)));

            return SocketOperation.Connect; // Waiting for connect to complete.
        } else if (this._state === StateConnectPending) {
            this._desc = this.describeSocket();
            this._state = StateConnected;
        }

        console.assert(this._state === StateConnected);
        return SocketOperation.None;
    }

    createSocket(options) {
        const socket = net.createConnection(options);
        socket.on("connect", () => this.socketConnected());
        return socket;
    }

    describeSocket() {
        return fdToString(this._fd, this._addr);
    }

    // Converts the error reported by the socket, or null when the peer closed the connection.
    translateError(err) {
        const address = addressToString(this._addr);
        return err === null ? new ConnectionLostException(address) : translateError(this._state, err, address);
    }

    register() {
        this._registered = true;
        this._fd.resume();
        if (this._exception) {
            this._bytesAvailableCallback();
        }
    }

    unregister() {
        if (this._fd === null) {
            console.assert(this._exception); // Socket creation failed.
            return;
        }
        this._registered = false;
        this._fd.pause();
    }

    close() {
        if (this._fd === null) {
            // Socket creation failed or the transceiver was not initialized yet. The latter happens when the
            // connection creation fails before it initializes the transceiver.
            return;
        }

        this._fd.end();
    }

    destroy() {
        if (this._fd === null) {
            // Socket creation failed or the transceiver was not initialized yet. The latter happens when the
            // connection creation fails before it initializes the transceiver.
            return;
        }
        this.uncork();
        this._fd.destroy();
        this._fd = null;
    }

    /**
     * Write the given byte buffer to the socket.
     *
     * @param byteBuffer the byte buffer to write.
     * @returns Whether or not the write operation completed synchronously.
     */
    write(byteBuffer) {
        if (this._exception) {
            throw this._exception;
        }
        console.assert(byteBuffer.remaining > 0);

        const length = byteBuffer.remaining;
        const completed = this.writeSocket(Buffer.from(byteBuffer.b, byteBuffer.position, length));
        byteBuffer.position += length;
        return completed;
    }

    // Returns whether the write completed synchronously. Calls the bytes written callback later when it did not. The
    // optional callback is called when the socket no longer uses bytes.
    writeSocket(bytes, callback) {
        if (bytes.length >= largeWriteSize) {
            this.uncork();
        } else if (!this._corked) {
            // Send all the messages written before we return to the event loop with a single system call.
            this._corked = true;
            this._fd.cork();
            process.nextTick(() => this.uncork());
        }

        let sync = true;
        sync = this._fd.write(bytes, null, err => {
            callback?.();
            // A failed write is reported by the socket's error or close event, not as written bytes.
            if (!sync && !err) {
                this._bytesWrittenCallback();
            }
        });
        sync ||= this._fd.writableLength === 0;
        return sync;
    }

    uncork() {
        if (this._corked) {
            this._corked = false;
            this._fd?.uncork();
        }
    }

    // True when the socket may still read from the buffers given to write.
    get hasPendingWrite() {
        return this._fd !== null && this._fd.writableLength > 0;
    }

    read(byteBuffer, moreData) {
        if (this._exception) {
            throw this._exception;
        }

        moreData.value = false;

        if (this._directBytes > 0) {
            console.assert(byteBuffer === this._directBuffer);
            byteBuffer.position += this._directBytes;
            this._directBytes = 0;
        } else if (this._available !== null) {
            const count = Math.min(this._available.length, byteBuffer.remaining);
            new Uint8Array(byteBuffer.b, byteBuffer.position, count).set(this._available.subarray(0, count));
            byteBuffer.position += count;
            this._available = count === this._available.length ? null : this._available.subarray(count);
            moreData.value = this._available !== null;
        }

        this._directBuffer = byteBuffer.remaining >= readBufferSize ? byteBuffer : null;
        return byteBuffer.remaining === 0;
    }

    // Returns the buffer for the next read from the socket.
    nextReadBuffer() {
        const buffer = this._directBuffer;
        if (buffer !== null && buffer.b !== null) {
            this._directView = new Uint8Array(buffer.b, buffer.position, buffer.remaining);
            return this._directView;
        }
        this._directView = null;
        return this._readBuffer;
    }

    type() {
        return "tcp";
    }

    getInfo(adapterName, connectionId) {
        console.assert(this._fd !== null);
        return new TCPConnectionInfo(
            adapterName,
            connectionId,
            this._fd.localAddress,
            this._fd.localPort,
            this._fd.remoteAddress,
            this._fd.remotePort,
        );
    }

    toString() {
        return this._desc;
    }

    socketConnected() {
        console.assert(this._connectedCallback !== null);
        this._connectedCallback();
    }

    addAvailable(bytes) {
        this._available = this._available === null ? bytes : Buffer.concat([this._available, bytes]);
    }

    // Returns whether the socket should continue reading.
    socketBytesAvailable(bytesRead, buf) {
        console.assert(this._bytesAvailableCallback !== null);

        if (buf === this._directView) {
            this._directBytes = bytesRead;
            this._bytesAvailableCallback();
        } else {
            this.addAvailable(buf.subarray(0, bytesRead));
            this._bytesAvailableCallback();

            if (this._available !== null && this._available.buffer === this._readBuffer.buffer) {
                // The socket is about to reuse the read buffer.
                this._available = Buffer.from(this._available);
            }
        }
        return true;
    }

    socketClosed(hadError) {
        if (hadError) {
            console.assert(this._exception !== null && this._exception !== undefined);
            return; // Already handled by the error callback.
        }

        this.fail(this.translateError(null));
    }

    socketError(err) {
        this.fail(this.translateError(err));
    }

    fail(exception) {
        this._exception = exception;
        if (this._state < StateConnected) {
            this._connectedCallback();
        } else if (this._registered) {
            this._bytesAvailableCallback();
        }
    }
}

function fdToString(fd, targetAddr) {
    if (fd === null) {
        return "<closed>";
    }
    return addressesToString(fd.localAddress, fd.localPort, fd.remoteAddress, fd.remotePort, targetAddr);
}

function addressToString(addr) {
    return `${addr.host}:${addr.port}`;
}

function translateError(state, err, address) {
    if (state < StateConnected) {
        if (connectionRefused(err.code)) {
            return new ConnectionRefusedException(address, { cause: err });
        } else if (connectionFailed(err.code)) {
            return new ConnectFailedException(address, { cause: err });
        }
    } else if (connectionLost(err.code)) {
        return new ConnectionLostException(address, { cause: err });
    }
    return new SocketException(`Socket error on ${address}.`, { cause: err });
}

// Combines an address and port into a host:port string, enclosing an IPv6 address in square brackets,
// e.g. [::1]:4061.
function addrToString(host, port) {
    return (host !== null && host.includes(":") ? `[${host}]` : host) + ":" + port;
}

function addressesToString(localHost, localPort, remoteHost, remotePort, targetAddr) {
    localHost = localHost === undefined ? null : localHost;
    remoteHost = remoteHost === undefined ? null : remoteHost;
    targetAddr = targetAddr === undefined ? null : targetAddr;

    const s = [];
    s.push("local address = ");
    s.push(addrToString(localHost, localPort));

    if (remoteHost === null && targetAddr !== null) {
        remoteHost = targetAddr.host;
        remotePort = targetAddr.port;
    }

    if (remoteHost === null) {
        s.push("\nremote address = <not connected>");
    } else {
        s.push("\nremote address = ");
        s.push(addrToString(remoteHost, remotePort));
    }

    return s.join("");
}

const ECONNABORTED = "ECONNABORTED";
const ECONNREFUSED = "ECONNREFUSED";
const ECONNRESET = "ECONNRESET";
const EHOSTUNREACH = "EHOSTUNREACH";
const ENETUNREACH = "ENETUNREACH";
const ENOTCONN = "ENOTCONN";
const EPIPE = "EPIPE";
const ESHUTDOWN = "ESHUTDOWN";
const ETIMEDOUT = "ETIMEDOUT";

function connectionRefused(err) {
    return err == ECONNREFUSED;
}

function connectionFailed(err) {
    return (
        err == ECONNREFUSED ||
        err == ETIMEDOUT ||
        err == ENETUNREACH ||
        err == EHOSTUNREACH ||
        err == ECONNRESET ||
        err == ESHUTDOWN ||
        err == ECONNABORTED
    );
}

function connectionLost(err) {
    return err == ECONNRESET || err == ENOTCONN || err == ESHUTDOWN || err == ECONNABORTED || err == EPIPE;
}

export { TcpTransceiver, readBufferSize, StateConnected };
