// Copyright (c) ZeroC, Inc.

import { ConnectFailedException, ConnectionLostException, SocketException } from "./LocalExceptions.js";
import { WSConnectionInfo, TCPConnectionInfo } from "./Connection.js";
import { ConnectionInfo as SSLConnectionInfo } from "./SSL/ConnectionInfo.js";
import { TcpTransceiver, readBufferSize, StateConnected } from "./TcpTransceiver.js";

import crypto from "crypto";
import net from "net";

const OP_CONT = 0;
const OP_TEXT = 1;
const OP_DATA = 2;
const OP_CLOSE = 8;
const OP_PING = 9;
const OP_PONG = 10;

const CLOSE_NORMAL = 1000;
const CLOSE_PROTOCOL_ERROR = 1002;
const CLOSE_NO_STATUS = 1005;

const acceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
const protocol = "ice.zeroc.com";
const maxHandshakeSize = 16 * 1024;

// The largest frame we send. Masking the payload copies it, so we mask and send a large message piece by piece.
const maxFrameSize = 256 * 1024;

// The largest header, and the padding that aligns the payload.
const maxFrameOverhead = 14 + 3;

// The frame masks must be unpredictable. We generate many at once because each call to the generator is expensive.
const masks = new Uint32Array(1024);
let nextMask = masks.length;

/**
 * The WebSocket transport for Node.js: a WebSocket client implemented directly over a TCP or TLS socket.
 *
 * The WebSocket class of Node.js copies and masks every message one byte at a time and does not notify its user when it
 * can accept more data, which makes it much slower for large messages.
 */
export class WSSocketTransceiver extends TcpTransceiver {
    constructor(instance, secure, addr, resource) {
        super(instance, addr, undefined);
        this._secure = secure;
        // Percent-encode the resource like the WebSocket class does. It can come from a proxy received from a peer, and
        // a line break in it would add headers to the handshake request.
        const { pathname, search } = new URL(`ws://localhost/${(resource ?? "").replace(/^\//, "")}`);
        this._resource = pathname + search;
        this._maxBufferedAmount = instance.properties().getIcePropertyAsInt("Ice.WS.MaxBufferedAmount");

        // An IPv6 address is enclosed in square brackets in the host:port and URI authority forms.
        const host = addr.host.includes(":") ? `[${addr.host}]` : addr.host;
        this._authority = addr.port === (secure ? 443 : 80) ? host : `${host}:${addr.port}`;
        this._url = `${secure ? "wss" : "ws"}://${this._authority}${this._resource}`;
        this._desc = `local address = <not available>\nremote address = ${host}:${addr.port}`;

        this._handshakeKey = null;
        this._handshakeData = null; // The bytes of the handshake response received so far; null once upgraded.
        this._upgraded = false;

        // The frame being received.
        this._header = Buffer.alloc(10);
        this._headerLength = 0;
        this._opcode = OP_CONT;
        this._frameRemaining = 0;
        this._controlPayload = Buffer.alloc(125);
        this._controlLength = 0;
        this._closeSent = false;

        // The memory used to send large frames, and whether the socket is using it.
        this._largeFrame = null;
        this._largeFrameInUse = false;
    }

    // The application can configure the WebSocket class of Node.js, for example to connect through a proxy, by
    // installing a global undici dispatcher. We leave the connection to this class when there is such a dispatcher.
    static isSupported() {
        return globalThis[Symbol.for("undici.globalDispatcher.1")] === undefined;
    }

    createSocket(options) {
        let socket;
        if (this._secure) {
            // Loaded on first use: most applications don't need it.
            const tls = process.getBuiltinModule("tls");
            socket = tls.connect({
                ...options,
                servername: net.isIP(options.host) ? "" : options.host,
                ALPNProtocols: ["http/1.1"],
            });
            socket.setNoDelay(); // tls.connect ignores the noDelay option.
            socket.on("secureConnect", () => this.sendHandshake());
        } else {
            socket = net.createConnection(options);
            socket.on("connect", () => this.sendHandshake());
        }
        return socket;
    }

    describeSocket() {
        return this._desc;
    }

    translateError(err) {
        if (this._state < StateConnected) {
            return new ConnectFailedException(this._url, { cause: err ?? undefined });
        } else {
            return new ConnectionLostException(this._url, { cause: err ?? undefined });
        }
    }

    fail(exception) {
        // Keep the first exception, for example the exception that describes a protocol error.
        if (this._exception === null) {
            super.fail(exception);
        }
    }

    close() {
        if (this._fd === null) {
            return;
        }
        if (this._upgraded) {
            this.sendClose(CLOSE_NORMAL);
        }
        super.close();
    }

    write(byteBuffer) {
        if (this._exception) {
            throw this._exception;
        }

        while (byteBuffer.remaining > 0) {
            let length = Math.min(byteBuffer.remaining, maxFrameSize);
            if (this._maxBufferedAmount > 0) {
                length = Math.min(length, this._maxBufferedAmount);
            }

            // Copy and mask the payload.
            const reuse = length >= maxFrameSize && !this._largeFrameInUse;
            if (reuse) {
                this._largeFrame ??= Buffer.allocUnsafeSlow(length + maxFrameOverhead);
                this._largeFrameInUse = true;
            }
            const { buffer: frame, offset } = createFrame(OP_DATA, length, reuse ? this._largeFrame : undefined);
            new Uint8Array(frame.buffer, frame.byteOffset + offset, length).set(
                new Uint8Array(byteBuffer.b, byteBuffer.position, length),
            );
            maskFrame(frame, offset);

            const completed = this.writeSocket(frame, reuse ? () => (this._largeFrameInUse = false) : undefined);
            byteBuffer.position += length;
            if (!completed) {
                return false;
            }
        }
        return true;
    }

    // The socket never reads from the buffers given to write: a frame holds a masked copy.
    get hasPendingWrite() {
        return false;
    }

    nextReadBuffer() {
        const buffer = this._directBuffer;
        // Read directly into the Ice buffer only what remains of the current frame.
        if (buffer !== null && buffer.b !== null && this._opcode < OP_CLOSE && this._frameRemaining >= readBufferSize) {
            this._directView = new Uint8Array(
                buffer.b,
                buffer.position,
                Math.min(buffer.remaining, this._frameRemaining),
            );
            return this._directView;
        }
        this._directView = null;
        return this._readBuffer;
    }

    socketBytesAvailable(bytesRead, buf) {
        if (this._exception !== null) {
            return false;
        }

        if (buf === this._directView) {
            this._frameRemaining -= bytesRead;
            return super.socketBytesAvailable(bytesRead, buf);
        }

        let bytes = buf.subarray(0, bytesRead);
        if (!this._upgraded) {
            bytes = this.readHandshake(bytes);
            if (bytes === null) {
                return this._exception === null;
            }
        }

        const { payload, exception } = this.readFrames(bytes);
        const upgrading = this._handshakeData !== null;
        if (upgrading) {
            // The connected callback also reads the payload received with the handshake response.
            this._handshakeData = null;
            if (payload.length > 0) {
                this.addAvailable(Buffer.from(payload));
            }
            this.socketConnected();
        } else if (payload.length > 0) {
            super.socketBytesAvailable(payload.length, payload);
        }

        if (exception !== null) {
            // The connection first processes the messages received before the failure.
            this.fail(exception);
            return false;
        }
        return true;
    }

    type() {
        return this._secure ? "wss" : "ws";
    }

    getInfo(adapterName, connectionId) {
        console.assert(this._fd !== null);
        let info = new TCPConnectionInfo(adapterName, connectionId, "", -1, this._addr.host, this._addr.port);
        if (this._secure) {
            info = new SSLConnectionInfo(info);
        }
        return new WSConnectionInfo(info, this._maxBufferedAmount);
    }

    sendHandshake() {
        if (this._fd === null) {
            return; // Destroyed while connecting.
        }
        this._handshakeKey = crypto.randomBytes(16).toString("base64");
        this._handshakeData = Buffer.alloc(0);
        this._fd.write(
            `GET ${this._resource} HTTP/1.1\r\n` +
                `Host: ${this._authority}\r\n` +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                `Sec-WebSocket-Protocol: ${protocol}\r\n` +
                "Sec-WebSocket-Version: 13\r\n" +
                `Sec-WebSocket-Key: ${this._handshakeKey}\r\n\r\n`,
            "latin1",
        );
        this._fd.resume();
    }

    // Returns the bytes that follow the handshake response, or null when the handshake is not complete or failed.
    readHandshake(bytes) {
        const data = Buffer.concat([this._handshakeData, bytes]);
        const end = data.indexOf("\r\n\r\n");
        if (end === -1) {
            this._handshakeData = data;
            if (data.length > maxHandshakeSize) {
                this.fail(this.translateError(new Error("The WebSocket handshake response is too large.")));
            }
            return null;
        }

        const [statusLine, ...lines] = data.toString("latin1", 0, end).split("\r\n");
        const headers = new Map();
        for (const line of lines) {
            const pos = line.indexOf(":");
            const name = line.substring(0, pos).trim().toLowerCase();
            const value = line.substring(pos + 1).trim();
            headers.set(name, headers.has(name) ? `${headers.get(name)}, ${value}` : value);
        }

        const accept = crypto
            .createHash("sha1")
            .update(this._handshakeKey + acceptGuid)
            .digest("base64");
        const hasToken = (name, token) =>
            (headers.get(name) ?? "").split(",").some(value => value.trim().toLowerCase() === token);

        if (
            !/^HTTP\/1\.1 101(\s|$)/.test(statusLine) ||
            !hasToken("upgrade", "websocket") ||
            !hasToken("connection", "upgrade") ||
            headers.get("sec-websocket-accept") !== accept ||
            (headers.get("sec-websocket-protocol") ?? protocol) !== protocol ||
            headers.has("sec-websocket-extensions")
        ) {
            this.fail(this.translateError(new Error(`Unexpected WebSocket handshake response: ${statusLine}`)));
            return null;
        }

        this._upgraded = true;
        return data.subarray(end + 4);
    }

    // Reads all the frames, or parts of frames, in bytes. Returns their payload, which is a part of bytes, and the
    // exception to report once this payload is processed.
    readFrames(bytes) {
        let start = 0;
        let end = 0;
        let pos = 0;
        try {
            while (pos < bytes.length) {
                if (this._frameRemaining === 0) {
                    // Read the frame header.
                    this._header[this._headerLength++] = bytes[pos++];
                    if (this.parseHeader() && this._frameRemaining === 0 && this._opcode >= OP_CLOSE) {
                        this.processControlFrame();
                    }
                    continue;
                }

                const length = Math.min(this._frameRemaining, bytes.length - pos);
                if (this._opcode >= OP_CLOSE) {
                    bytes.copy(this._controlPayload, this._controlLength, pos, pos + length);
                    this._controlLength += length;
                } else if (start === end) {
                    start = pos;
                    end = pos + length;
                } else {
                    // Remove the frame header between two payloads.
                    bytes.copyWithin(end, pos, pos + length);
                    end += length;
                }
                pos += length;
                this._frameRemaining -= length;
                if (this._frameRemaining === 0 && this._opcode >= OP_CLOSE) {
                    this.processControlFrame();
                }
            }
        } catch (exception) {
            return { payload: bytes.subarray(start, end), exception };
        }
        return { payload: bytes.subarray(start, end), exception: null };
    }

    // Returns true, and prepares to read the payload, when the header is complete.
    parseHeader() {
        const header = this._header;
        if (this._headerLength < 2) {
            return false;
        }

        let length = header[1] & 0x7f;
        if (length === 126) {
            if (this._headerLength < 4) {
                return false;
            }
            length = header.readUInt16BE(2);
        } else if (length === 127) {
            if (this._headerLength < 10) {
                return false;
            }
            length = header.readUInt32BE(2) * 2 ** 32 + header.readUInt32BE(6);
        }
        this._headerLength = 0;

        const final = (header[0] & 0x80) !== 0;
        const opcode = header[0] & 0x0f;
        if ((header[0] & 0x70) !== 0) {
            this.protocolError("reserved bits set in a frame header");
        } else if ((header[1] & 0x80) !== 0) {
            this.protocolError("received a masked frame from the server");
        } else if (opcode === OP_TEXT) {
            this.protocolError("text frames are not supported");
        } else if (opcode > OP_PONG || (opcode > OP_DATA && opcode < OP_CLOSE)) {
            this.protocolError(`unsupported opcode ${opcode}`);
        } else if (opcode >= OP_CLOSE && (!final || length > 125)) {
            this.protocolError("invalid control frame");
        } else if (!Number.isSafeInteger(length)) {
            this.protocolError("invalid frame length");
        }

        this._opcode = opcode;
        this._frameRemaining = length;
        this._controlLength = 0;
        return true;
    }

    processControlFrame() {
        const payload = this._controlPayload.subarray(0, this._controlLength);
        if (this._opcode === OP_PING) {
            this.sendControlFrame(OP_PONG, payload);
        } else if (this._opcode === OP_CLOSE) {
            const code = payload.length >= 2 ? payload.readUInt16BE(0) : CLOSE_NO_STATUS;
            this.sendClose(CLOSE_NORMAL);
            if (code === CLOSE_NORMAL) {
                throw new ConnectionLostException(this._url);
            } else {
                throw new SocketException(`Connection to ${this._url} closed.`, {
                    cause: new Error(`WebSocket close code ${code}: ${payload.toString("utf8", 2)}`),
                });
            }
        }
        // Nothing to do for a pong frame.
    }

    protocolError(message) {
        this.sendClose(CLOSE_PROTOCOL_ERROR);
        throw new SocketException(`Connection to ${this._url} closed.`, {
            cause: new Error(`WebSocket protocol error: ${message}`),
        });
    }

    sendClose(code) {
        if (!this._closeSent) {
            const payload = Buffer.alloc(2);
            payload.writeUInt16BE(code);
            this.sendControlFrame(OP_CLOSE, payload);
            this._closeSent = true;
        }
    }

    sendControlFrame(opcode, payload) {
        if (!this._closeSent && this._fd.writable) {
            const { buffer: frame, offset } = createFrame(opcode, payload.length);
            payload.copy(frame, offset);
            maskFrame(frame, offset);
            this._fd.write(frame);
        }
    }
}

// Creates a frame with its header. The payload starts at the returned offset, on a 4-byte boundary in memory.
// The optional memory has room for length + maxFrameOverhead bytes.
function createFrame(opcode, length, memory) {
    const headerLength = length <= 125 ? 6 : length <= 0xffff ? 8 : 14;
    memory ??= Buffer.allocUnsafe(length + maxFrameOverhead);
    const padding = -(memory.byteOffset + headerLength) & 3;
    const buffer = memory.subarray(padding, padding + headerLength + length);

    buffer[0] = 0x80 | opcode;
    if (length <= 125) {
        buffer[1] = 0x80 | length;
    } else if (length <= 0xffff) {
        buffer[1] = 0x80 | 126;
        buffer.writeUInt16BE(length, 2);
    } else {
        buffer[1] = 0x80 | 127;
        buffer.writeUInt32BE(0, 2);
        buffer.writeUInt32BE(length, 6);
    }

    if (nextMask === masks.length) {
        crypto.randomFillSync(masks);
        nextMask = 0;
    }
    buffer.writeUInt32LE(masks[nextMask++], headerLength - 4);
    return { buffer, offset: headerLength };
}

// Masks the payload of a frame, in place.
function maskFrame(frame, offset) {
    const length = frame.length - offset;
    const wordCount = length >>> 2;
    const words = new Uint32Array(frame.buffer, frame.byteOffset + offset, wordCount);
    // The mask in the byte order of this machine.
    const mask = new Uint32Array(Uint8Array.prototype.slice.call(frame, offset - 4, offset).buffer)[0];
    for (let i = 0; i < wordCount; ++i) {
        words[i] ^= mask;
    }
    for (let i = wordCount << 2; i < length; ++i) {
        frame[offset + i] ^= frame[offset - 4 + (i & 3)];
    }
}
