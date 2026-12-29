// Copyright (c) ZeroC, Inc.

#nullable enable

using Ice.Internal;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Tasks.Sources;

namespace Ice.SSL;

/// <summary>
/// The stream between an SslStream and a non-blocking socket monitored by the selector of an Ice thread pool. A read or
/// write that would block remains pending until the socket is ready and its transceiver calls <see cref="resume" />.
/// </summary>
internal sealed class SelectorStream : Stream
{
    private readonly object _mutex = new();
    private readonly Socket _socket;
    private readonly Operation _read;
    private readonly Operation _write;
    private readonly Action _pendingInHandshake;
    private Memory<byte> _readBuffer;
    private ReadOnlyMemory<byte> _writeBuffer;
    private bool _handshake = true;
    private bool _drained;
    private bool _aborted;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        bool notify;
        ValueTask<int> result;
        lock (_mutex)
        {
            Debug.Assert(!_read.isPending);
            throwIfAborted();
            if (!_drained)
            {
                int count = receive(buffer.Span);
                if (count >= 0)
                {
                    return new(count);
                }
            }
            _readBuffer = buffer;
            result = new(_read, _read.start(_handshake));
            notify = _handshake;
        }
        if (notify)
        {
            _pendingInHandshake();
        }
        return result;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        bool notify;
        ValueTask result;
        lock (_mutex)
        {
            Debug.Assert(!_write.isPending);
            throwIfAborted();
            if (send(ref buffer))
            {
                return default;
            }
            _writeBuffer = buffer;
            result = new(_write, _write.start(_handshake));
            notify = _handshake;
        }
        if (notify)
        {
            _pendingInHandshake();
        }
        return result;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // SslStream uses only the asynchronous methods, since we call only its asynchronous methods.

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Initializes a new instance of the <see cref="SelectorStream" /> class.</summary>
    /// <param name="socket">The connected, non-blocking socket. This stream does not close it.</param>
    /// <param name="pendingInHandshake">Called when an operation starts to wait during the handshake.</param>
    internal SelectorStream(Socket socket, Action pendingInHandshake)
    {
        _socket = socket;
        _pendingInHandshake = pendingInHandshake;
        _read = new Operation();
        _write = new Operation();
    }

    /// <summary>Gets the operations that wait for the socket to be ready.</summary>
    internal int pendingOperations
    {
        get
        {
            lock (_mutex)
            {
                return (_read.isPending ? SocketOperation.Read : SocketOperation.None) |
                    (_write.isPending ? SocketOperation.Write : SocketOperation.None);
            }
        }
    }

    /// <summary>Notifies this stream that the handshake is complete. During the handshake, the continuations of a
    /// pending operation run on a .NET thread pool thread because they can call certificate validation callbacks. After
    /// the handshake, they run in <see cref="resume" />.</summary>
    internal void handshakeCompleted()
    {
        lock (_mutex)
        {
            _handshake = false;
        }
    }

    /// <summary>Retries the pending operations.</summary>
    /// <param name="operations">The operations to retry.</param>
    internal void resume(int operations)
    {
        if ((operations & SocketOperation.Read) != 0)
        {
            int count = -1;
            IOException? exception = null;
            lock (_mutex)
            {
                _drained = false;
                if (_read.isPending)
                {
                    try
                    {
                        count = receive(_readBuffer.Span);
                    }
                    catch (IOException ex)
                    {
                        exception = ex;
                    }
                    if (count >= 0 || exception is not null)
                    {
                        _readBuffer = default;
                        _read.isPending = false;
                    }
                }
            }
            // Outside the lock because this can run the continuation synchronously.
            if (exception is not null)
            {
                _read.setException(exception);
            }
            else if (count >= 0)
            {
                _read.setResult(count);
            }
        }

        if ((operations & SocketOperation.Write) != 0)
        {
            bool done = false;
            IOException? exception = null;
            lock (_mutex)
            {
                if (_write.isPending)
                {
                    try
                    {
                        done = send(ref _writeBuffer);
                    }
                    catch (IOException ex)
                    {
                        exception = ex;
                    }
                    if (done || exception is not null)
                    {
                        _writeBuffer = default;
                        _write.isPending = false;
                    }
                }
            }
            if (exception is not null)
            {
                _write.setException(exception);
            }
            else if (done)
            {
                _write.setResult(0);
            }
        }
    }

    /// <summary>Makes the pending operations fail, as well as all future operations.</summary>
    internal void abort()
    {
        bool readPending;
        bool writePending;
        lock (_mutex)
        {
            _aborted = true;
            readPending = _read.isPending;
            writePending = _write.isPending;
            _read.isPending = false;
            _write.isPending = false;
            _readBuffer = default;
            _writeBuffer = default;
        }
        if (readPending)
        {
            _read.setException(new ObjectDisposedException(nameof(SelectorStream)));
        }
        if (writePending)
        {
            _write.setException(new ObjectDisposedException(nameof(SelectorStream)));
        }
    }

    private void throwIfAborted() => ObjectDisposedException.ThrowIf(_aborted, this);

    // Returns -1 when the operation would block, and 0 when the peer closed the connection.
    private int receive(Span<byte> buffer)
    {
        while (true)
        {
            int count = _socket.Receive(buffer, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                // A short read tells us that there is nothing left to read for now.
                _drained = count > 0 && count < buffer.Length;
                return count;
            }
            else if (error == SocketError.WouldBlock)
            {
                _drained = true;
                return -1;
            }
            else if (error != SocketError.Interrupted)
            {
                var ex = new System.Net.Sockets.SocketException((int)error);
                throw new IOException(ex.Message, ex);
            }
        }
    }

    // Returns false when the operation would block. In this case, buffer holds the bytes left to send.
    private bool send(ref ReadOnlyMemory<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int count = _socket.Send(buffer.Span, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                buffer = buffer[count..];
            }
            else if (error == SocketError.WouldBlock)
            {
                return false;
            }
            else if (error != SocketError.Interrupted)
            {
                var ex = new System.Net.Sockets.SocketException((int)error);
                throw new IOException(ex.Message, ex);
            }
        }
        return true;
    }

    private sealed class Operation : IValueTaskSource<int>, IValueTaskSource
    {
        internal bool isPending { get; set; }

        private ManualResetValueTaskSourceCore<int> _core;

        public int GetResult(short token) => _core.GetResult(token);

        void IValueTaskSource.GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);

        internal short start(bool runContinuationsAsynchronously)
        {
            _core.Reset();
            _core.RunContinuationsAsynchronously = runContinuationsAsynchronously;
            isPending = true;
            return _core.Version;
        }

        internal void setResult(int result) => _core.SetResult(result);

        internal void setException(System.Exception exception) => _core.SetException(exception);
    }
}
