// Copyright (c) ZeroC, Inc.

package com.zeroc.Ice;

import java.util.ArrayDeque;

/**
 * Keeps the buffers of the replies already sent, to marshal new replies into them. A direct buffer is expensive to
 * create, but saves a copy when we write it to a socket. The buffers at the head of the queue are the last used ones.
 */
final class BufferCache {
    BufferCache(boolean direct) {
        _direct = direct;
    }

    /**
     * Takes a buffer from this cache.
     *
     * @return an empty buffer
     */
    Buffer take() {
        synchronized (_buffers) {
            Buffer buffer = _buffers.pollFirst();
            if (buffer != null) {
                return buffer;
            }
        }
        // Not direct: we don't know yet whether we'll get this buffer back.
        return new Buffer(false);
    }

    /**
     * Gives a buffer to this cache. The caller must not use this buffer afterwards.
     *
     * @param buffer the buffer
     */
    void give(Buffer buffer) {
        buffer.reset();
        synchronized (_buffers) {
            if (_buffers.size() < _maxSize) {
                _buffers.addFirst(buffer.isDirect() == _direct ? buffer : new Buffer(_direct));
            }
        }
    }

    private final boolean _direct;
    private final int _maxSize = Runtime.getRuntime().availableProcessors();
    private final ArrayDeque<Buffer> _buffers = new ArrayDeque<>();
}
