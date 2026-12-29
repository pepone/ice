// Copyright (c) ZeroC, Inc.

import { TimerUtil as Timer } from "./TimerUtil.js";

const bufferOverflowExceptionMsg = "BufferOverflowException";
const bufferUnderflowExceptionMsg = "BufferUnderflowException";
const indexOutOfBoundsExceptionMsg = "IndexOutOfBoundsException";

const minCapacity = 1024;

// The limits of a BufferPool, in bytes.
const maxSmallCapacity = 512 * 1024;
const maxSmallSize = 2 * 1024 * 1024;
const maxLargeSize = 64 * 1024 * 1024;

// How long a BufferPool keeps large buffers, in milliseconds.
const largeBufferLifetime = 1000;

export class Buffer {
    // The optional pool is a BufferPool that provides the memory of this buffer.
    constructor(buffer, pool) {
        this._pool = pool;
        if (buffer !== undefined) {
            this.b = buffer;
            this.v = new DataView(this.b);
            this._limit = this.b.byteLength;
        } else {
            this.b = null; // ArrayBuffer
            this.v = null; // DataView
            this._limit = 0;
        }
        this._position = 0;
    }

    // Returns the memory of this buffer to its pool. The caller guarantees that nothing else uses this memory.
    release() {
        if (this._pool !== undefined && this.v !== null) {
            this._pool.release(this.v);
        }
        this.clear();
    }

    empty() {
        return this._limit === 0;
    }

    resize(n) {
        if (n === 0) {
            this.clear();
        } else if (n > this.capacity) {
            this.reserve(n);
        }
        this._limit = n;
    }

    clear() {
        this.b = null;
        this.v = null;
        this._position = 0;
        this._limit = 0;
    }

    //
    // Call expand(n) to add room for n additional bytes. Note that expand()
    // examines the current position of the buffer first; we don't want to
    // expand the buffer if the caller is writing to a location that is
    // already in the buffer.
    //
    expand(n) {
        const sz = this.capacity === 0 ? n : this._position + n;
        if (sz > this._limit) {
            this.resize(sz);
        }
    }

    reserve(n) {
        if (n > this.capacity) {
            const capacity = Math.max(minCapacity, n, 2 * this.capacity);
            if (this._pool !== undefined) {
                const v = this._pool.allocate(capacity);
                if (this.b !== null) {
                    new Uint8Array(v.buffer).set(new Uint8Array(this.b, 0, this._limit));
                    this._pool.release(this.v);
                }
                this.b = v.buffer;
                this.v = v;
                return;
            }
            if (!this.b) {
                this.b = new ArrayBuffer(capacity);
            } else {
                const b = new Uint8Array(capacity);
                b.set(new Uint8Array(this.b, 0, this._limit));
                this.b = b.buffer;
            }
            this.v = new DataView(this.b);
        } else if (n < this.capacity) {
            this.b = this.b.slice(0, n);
            this.v = new DataView(this.b);
        }
    }

    put(v) {
        if (this._position === this._limit) {
            throw new RangeError(bufferOverflowExceptionMsg);
        }
        this.v.setUint8(this._position, v);
        this._position++;
    }

    putAt(i, v) {
        if (i >= this._limit) {
            throw new RangeError(indexOutOfBoundsExceptionMsg);
        }
        this.v.setUint8(i, v);
    }

    putArray(v) {
        // Expects an Uint8Array
        if (!(v instanceof Uint8Array)) {
            throw new TypeError("argument is not a Uint8Array");
        }
        if (v.byteLength > 0) {
            if (this._position + v.length > this._limit) {
                throw new RangeError(bufferOverflowExceptionMsg);
            }
            new Uint8Array(this.b, this._position, v.byteLength).set(v);
            this._position += v.byteLength;
        }
    }

    putShort(v) {
        if (this._position + 2 > this._limit) {
            throw new RangeError(bufferOverflowExceptionMsg);
        }
        this.v.setInt16(this._position, v, true);
        this._position += 2;
    }

    putInt(v) {
        if (this._position + 4 > this._limit) {
            throw new RangeError(bufferOverflowExceptionMsg);
        }
        this.v.setInt32(this._position, v, true);
        this._position += 4;
    }

    putIntAt(i, v) {
        if (i + 4 > this._limit || i < 0) {
            throw new RangeError(indexOutOfBoundsExceptionMsg);
        }
        this.v.setInt32(i, v, true);
    }

    putFloat(v) {
        if (this._position + 4 > this._limit) {
            throw new RangeError(bufferOverflowExceptionMsg);
        }
        this.v.setFloat32(this._position, v, true);
        this._position += 4;
    }

    putDouble(v) {
        if (this._position + 8 > this._limit) {
            throw new RangeError(bufferOverflowExceptionMsg);
        }
        this.v.setFloat64(this._position, v, true);
        this._position += 8;
    }

    putLong(v) {
        if (this._position + 8 > this._limit) {
            throw new RangeError(bufferOverflowExceptionMsg);
        }
        this.v.setBigInt64(this._position, v, true);
        this._position += 8;
    }

    get() {
        if (this._position >= this._limit) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        const v = this.v.getUint8(this._position);
        this._position++;
        return v;
    }

    getAt(i) {
        if (i < 0 || i >= this._limit) {
            throw new RangeError(indexOutOfBoundsExceptionMsg);
        }
        return this.v.getUint8(i);
    }

    getArray(length) {
        if (this._position + length > this._limit) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        let array;
        if (length > maxSmallCapacity) {
            array = new Uint8Array(allocateLarge(length));
            array.set(new Uint8Array(this.b, this._position, length));
        } else {
            array = new Uint8Array(this.b.slice(this._position, this._position + length));
        }
        this._position += length;
        return array;
    }

    getArrayAt(position, length) {
        if (position + length > this._limit) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }

        if (length === undefined) {
            return new Uint8Array(this.b.slice(position));
        } else {
            return new Uint8Array(this.b.slice(position, position + length));
        }
    }

    getShort() {
        if (this._limit - this._position < 2) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        const v = this.v.getInt16(this._position, true);
        this._position += 2;
        return v;
    }

    getInt() {
        if (this._limit - this._position < 4) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        const v = this.v.getInt32(this._position, true);
        this._position += 4;
        return v;
    }

    getFloat() {
        if (this._limit - this._position < 4) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        const v = this.v.getFloat32(this._position, true);
        this._position += 4;
        return v;
    }

    getDouble() {
        if (this._limit - this._position < 8) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        const v = this.v.getFloat64(this._position, true);
        this._position += 8;
        return v;
    }

    getLong() {
        if (this._limit - this._position < 8) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        const v = this.v.getBigInt64(this._position, true);
        this._position += 8;
        return v;
    }

    // Returns a zero-copy Uint8Array view over the underlying ArrayBuffer and advances the position.
    // Unlike getArray, the returned view shares memory with the buffer.
    // Throws RangeError if there are not enough bytes remaining.
    getView(length) {
        if (this._position + length > this._limit) {
            throw new RangeError(bufferUnderflowExceptionMsg);
        }
        const view = new Uint8Array(this.b, this._position, length);
        this._position += length;
        return view;
    }

    get position() {
        return this._position;
    }

    set position(value) {
        // A position must be an integer in [0, limit]. Using Number.isInteger also rejects non-finite values such as
        // NaN/undefined, which would otherwise slip past the < 0 / > limit comparisons and corrupt the buffer.
        if (!Number.isInteger(value) || value < 0 || value > this._limit) {
            throw new RangeError(indexOutOfBoundsExceptionMsg);
        }
        this._position = value;
    }

    get limit() {
        return this._limit;
    }

    get capacity() {
        return this.b === null ? 0 : this.b.byteLength;
    }

    get remaining() {
        return this._limit - this._position;
    }
}

/**
 * Keeps the memory of the messages of completed invocations for the next messages. Allocating an ArrayBuffer is
 * expensive: its memory lives outside the JavaScript heap, is always zero-filled, and is only released by the garbage
 * collector.
 */
export class BufferPool {
    constructor() {
        this._small = []; // The free lists of DataViews with a capacity of 1 KB, 2 KB, 4 KB...
        for (let capacity = minCapacity; capacity <= maxSmallCapacity; capacity *= 2) {
            this._small.push([]);
        }
        this._smallSize = 0;
        this._large = []; // The free DataViews with a larger capacity.
        this._largeSize = 0;
        this._timerId = undefined;
        this._destroyed = false;
    }

    // Returns a DataView over a whole ArrayBuffer with a capacity of at least n bytes. Its content is unspecified.
    allocate(n) {
        if (n <= maxSmallCapacity) {
            const index = smallIndex(n);
            const views = this._small[index];
            if (views.length > 0) {
                const view = views.pop();
                this._smallSize -= view.byteLength;
                return view;
            }
            return new DataView(new ArrayBuffer(minCapacity << index));
        }

        // Don't use a much larger buffer than necessary.
        const i = this._large.findIndex(view => view.byteLength >= n && view.byteLength <= 2 * n);
        if (i !== -1) {
            const [view] = this._large.splice(i, 1);
            this._largeSize -= view.byteLength;
            return view;
        }
        return new DataView(allocateLarge(n));
    }

    // The caller must no longer use the view and its buffer.
    release(view) {
        const capacity = view.byteLength;
        if (this._destroyed) {
            return;
        }

        if (capacity <= maxSmallCapacity) {
            const index = smallIndex(capacity);
            // Ignore a buffer that was not allocated by a pool.
            if (capacity === minCapacity << index && this._smallSize + capacity <= maxSmallSize) {
                this._small[index].push(view);
                this._smallSize += capacity;
            }
        } else if (this._largeSize + capacity <= maxLargeSize) {
            this._large.push(view);
            this._largeSize += capacity;
            // Keep large buffers only for a short time.
            if (this._timerId === undefined) {
                this._timerId = Timer.setTimeout(() => this.releaseLarge(), largeBufferLifetime);
                this._timerId.unref?.(); // Node.js only: don't keep the process alive.
            }
        }
    }

    releaseLarge() {
        this._timerId = undefined;
        this._large = [];
        this._largeSize = 0;
    }

    destroy() {
        this._destroyed = true;
        if (this._timerId !== undefined) {
            Timer.clearTimeout(this._timerId);
        }
        this.releaseLarge();
        this._small.forEach(views => (views.length = 0));
        this._smallSize = 0;
    }
}

// Allocates an ArrayBuffer that the caller overwrites. In Node.js, this avoids filling it with zeros first.
function allocateLarge(n) {
    const buffer = globalThis.Buffer?.allocUnsafeSlow?.(n).buffer;
    return buffer instanceof ArrayBuffer && buffer.byteLength === n ? buffer : new ArrayBuffer(n);
}

// Returns the index of the smallest capacity of at least n bytes.
function smallIndex(n) {
    return n <= minCapacity ? 0 : 32 - Math.clz32((n - 1) >>> 10);
}
