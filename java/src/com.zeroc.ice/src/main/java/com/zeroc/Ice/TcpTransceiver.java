// Copyright (c) ZeroC, Inc.

package com.zeroc.Ice;

import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.channels.SelectableChannel;

final class TcpTransceiver implements Transceiver {
    @Override
    public SelectableChannel fd() {
        assert (_stream != null);
        return _stream.fd();
    }

    @Override
    public void setReadyCallback(ReadyCallback callback) {
        _readyCallback = callback;
    }

    @Override
    public int initialize(Buffer readBuffer, Buffer writeBuffer) {
        return _stream.connect(readBuffer, writeBuffer);
    }

    @Override
    public int closing(boolean initiator, LocalException ex) {
        // If we are initiating the connection closure, wait for the peer to close the TCP/IP
        // connection. Otherwise, close immediately.
        return initiator ? SocketOperation.Read : SocketOperation.None;
    }

    @Override
    public void close() {
        _stream.close();
    }

    @Override
    public EndpointI bind() {
        assert false;
        return null;
    }

    @Override
    public int write(Buffer buf) {
        return _stream.write(buf);
    }

    @Override
    public int read(Buffer buf) {
        if (!_readAhead || !_stream.isConnected()) {
            return _stream.read(buf);
        }

        // Start with the bytes already received.
        if (_received != null) {
            fill(buf.b);
        }

        if (buf.b.hasRemaining()) {
            // _received is empty.
            if (_received == null) {
                _received = new Buffer(true);
                _received.resize(minReceivedSize, true);
                _received.limit(0);
            } else if (_receivedFull && _received.size() < maxReceivedSize) {
                _received.resize(2 * _received.size(), true);
                _received.limit(0);
            }
            _receivedFull = false;

            if (buf.b.remaining() >= _received.size()) {
                _stream.read(buf);
            } else {
                _received.position(0);
                _received.limit(_received.size());
                try {
                    _stream.read(_received);
                } finally {
                    _receivedFull = !_received.b.hasRemaining();
                    _received.flip();
                }
                fill(buf.b);
            }
        }

        // The selector only knows about the bytes that are still in the socket.
        boolean ready = _received != null && _received.b.hasRemaining();
        if (ready != _ready) {
            _ready = ready;
            _readyCallback.ready(SocketOperation.Read, ready);
        }
        return buf.b.hasRemaining() ? SocketOperation.Read : SocketOperation.None;
    }

    @Override
    public String protocol() {
        return _instance.protocol();
    }

    @Override
    public String toString() {
        return _stream.toString();
    }

    @Override
    public String toDetailedString() {
        return toString();
    }

    @Override
    public ConnectionInfo getInfo(boolean incoming, String adapterName, String connectionId) {
        if (_stream.fd() == null) {
            return new TCPConnectionInfo(incoming, adapterName, connectionId);
        } else {
            // A closed SocketChannel's socket still reports its addresses, so there is no need to check
            // whether the channel is open.
            Socket socket = _stream.fd().socket();

            String remoteAddress = "";
            int remotePort = -1;
            if (socket.getInetAddress() != null) {
                remoteAddress = socket.getInetAddress().getHostAddress();
                remotePort = socket.getPort();
            }

            int rcvSize = Network.getRecvBufferSizeNoThrow(_stream.fd());
            int sndSize = Network.getSendBufferSizeNoThrow(_stream.fd());

            return new TCPConnectionInfo(
                incoming,
                adapterName,
                connectionId,
                socket.getLocalAddress().getHostAddress(),
                socket.getLocalPort(),
                remoteAddress,
                remotePort,
                rcvSize,
                sndSize);
        }
    }

    @Override
    public void checkSendSize(Buffer buf) {}

    @Override
    public void setBufferSize(int rcvSize, int sndSize) {
        _stream.setBufferSize(rcvSize, sndSize);
    }

    TcpTransceiver(ProtocolInstance instance, StreamSocket stream) {
        _instance = instance;
        _stream = stream;
    }

    /**
     * Allows {@link #read} to receive more bytes than requested, to receive a small message with a single system call.
     * This method must not be called when another transceiver uses this transceiver, since they would then share the
     * ready callback.
     */
    void enableReadAhead() {
        _readAhead = true;
    }

    /** Moves bytes from _received to buf. */
    private void fill(ByteBuffer buf) {
        int count = Math.min(_received.b.remaining(), buf.remaining());
        if (count > 0) {
            int limit = _received.b.limit();
            _received.limit(_received.b.position() + count);
            buf.put(_received.b);
            _received.limit(limit);
        }
    }

    // The size of _received starts small and doubles when a read fills it, to save memory on idle connections.
    private static final int minReceivedSize = 1024;
    private static final int maxReceivedSize = 16 * 1024;

    private final ProtocolInstance _instance;
    private final StreamSocket _stream;

    private ReadyCallback _readyCallback;
    private boolean _readAhead;
    private Buffer _received; // Holds bytes received but not requested yet, between its position and limit.
    private boolean _receivedFull; // True when the last read into _received filled it.
    private boolean _ready; // The last value given to _readyCallback.
}
