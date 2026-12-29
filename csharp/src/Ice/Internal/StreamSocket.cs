// Copyright (c) ZeroC, Inc.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Ice.Internal;

#pragma warning disable CA1001 // _readEventArgs and _writeEventArgs are disposed by destroy.
internal sealed class StreamSocket
#pragma warning restore CA1001
{
    public StreamSocket(
        ProtocolInstance instance,
        NetworkProxy proxy,
        EndPoint addr,
        EndPoint sourceAddr,
        TcpBufSize bufSize)
    {
        _instance = instance;
        _proxy = proxy;
        _addr = addr;
        _sourceAddr = sourceAddr;
        _fd = Network.createSocket(false, (_proxy != null ? _proxy.getAddress() : _addr).AddressFamily);
        _state = StateNeedConnect;

        init(bufSize);
    }

    public StreamSocket(ProtocolInstance instance, Socket fd, TcpBufSize bufSize)
    {
        _instance = instance;
        _fd = fd;
        _state = StateConnected;
        try
        {
            _desc = Network.fdToString(_fd);
        }
        catch (System.Exception)
        {
            Network.closeSocketNoThrow(_fd);
            throw;
        }
        init(bufSize);
    }

    public void enableSelector() => _useSelector = true;

    public int connect(Buffer readBuffer, Buffer writeBuffer, ref bool moreData)
    {
        if (_state == StateNeedConnect)
        {
            _state = StateConnectPending;
            if (_useSelector)
            {
                startConnect();
            }
            return SocketOperation.Connect;
        }
        else if (_state <= StateConnectPending)
        {
            SocketError error = _useSelector ?
                (SocketError)(int)_fd.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error) :
                _writeEventArgs.SocketError;
            if (error != SocketError.Success)
            {
                var ex = new System.Net.Sockets.SocketException((int)error);
                if (Network.connectionRefused(ex))
                {
                    throw new Ice.ConnectionRefusedException(_addr, ex);
                }
                else
                {
                    throw new Ice.ConnectFailedException(_addr, ex);
                }
            }
            _desc = Network.fdToString(_fd, _proxy, _addr);
            _state = _proxy != null ? StateProxyWrite : StateConnected;
        }

        if (_state == StateProxyWrite)
        {
            _proxy.beginWrite(_addr, writeBuffer);
            return SocketOperation.Write;
        }
        else if (_state == StateProxyRead)
        {
            _proxy.beginRead(readBuffer);
            return SocketOperation.Read;
        }
        else if (_state == StateProxyConnected)
        {
            _proxy.finish(readBuffer, writeBuffer);

            readBuffer.clear();
            writeBuffer.clear();

            _state = StateConnected;
        }

        Debug.Assert(_state == StateConnected);
        return SocketOperation.None;
    }

    public Socket fd() => _fd;

    public void setBufferSize(int rcvSize, int sndSize) => Network.setTcpBufSize(_fd, rcvSize, sndSize, _instance);

    public int read(Buffer buf, ref bool hasMoreData)
    {
        if (_state == StateProxyRead)
        {
            while (true)
            {
                int ret = read(buf.b);
                hasMoreData = _readAheadPos < _readAheadEnd;
                if (ret == 0)
                {
                    return SocketOperation.Read;
                }

                _state = toState(_proxy.endRead(buf));
                if (_state != StateProxyRead)
                {
                    return SocketOperation.None;
                }
            }
        }
        read(buf.b);
        hasMoreData = _readAheadPos < _readAheadEnd;
        return buf.b.hasRemaining() ? SocketOperation.Read : SocketOperation.None;
    }

    public int write(Buffer buf)
    {
        if (_state == StateProxyWrite)
        {
            while (true)
            {
                int ret = write(buf.b);
                if (ret == 0)
                {
                    return SocketOperation.Write;
                }
                _state = toState(_proxy.endWrite(buf));
                if (_state != StateProxyWrite)
                {
                    return SocketOperation.None;
                }
            }
        }
        write(buf.b);
        return buf.b.hasRemaining() ? SocketOperation.Write : SocketOperation.None;
    }

    public bool startRead(Buffer buf, AsyncCallback callback, object state)
    {
        Debug.Assert(_fd != null && _readEventArgs != null);

        try
        {
            _readCallback = callback;
            _readCount = buf.b.remaining();
            if (_readAheadPos < _readAheadEnd)
            {
                return true; // finishRead gets the data from _readAheadBuffer.
            }

            _readEventArgs.UserToken = state;
            if (_readCount < ReadAheadSize)
            {
                _readAheadBuffer ??= new byte[ReadAheadSize];
                _readEventArgs.SetBuffer(_readAheadBuffer, 0, ReadAheadSize);
            }
            else
            {
                _readEventArgs.SetBuffer(buf.b.rawBytes(), buf.b.position(), _readCount);
            }
            return !_fd.ReceiveAsync(_readEventArgs);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            if (Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(_addr, ex);
            }
            throw new Ice.SocketException(ex);
        }
    }

    public void finishRead(Buffer buf)
    {
        if (_fd == null) // Transceiver was closed
        {
            return;
        }

        Debug.Assert(_fd != null && _readEventArgs != null);
        try
        {
            if (_readAheadPos == _readAheadEnd)
            {
                if (_readEventArgs.SocketError != SocketError.Success)
                {
                    throw new System.Net.Sockets.SocketException((int)_readEventArgs.SocketError);
                }
                int ret = _readEventArgs.BytesTransferred;
                bool readAhead = _readEventArgs.Buffer == _readAheadBuffer;
                _readEventArgs.SetBuffer(null, 0, 0);

                if (ret == 0)
                {
                    throw new Ice.ConnectionLostException(_addr);
                }

                Debug.Assert(ret > 0);
                if (readAhead)
                {
                    _readAheadPos = 0;
                    _readAheadEnd = ret;
                }
                else
                {
                    buf.b.position(buf.b.position() + ret);
                }
            }

            if (_readAheadPos < _readAheadEnd)
            {
                // The buffer can have more room now than when startRead was called.
                int count = Math.Min(_readAheadEnd - _readAheadPos, _readCount);
                buf.b.put(_readAheadBuffer, _readAheadPos, count);
                _readAheadPos += count;
            }

            if (_state == StateProxyRead)
            {
                _state = toState(_proxy.endRead(buf));
            }
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            if (Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(_addr, ex);
            }
            throw new Ice.SocketException(ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new Ice.ConnectionLostException(_addr, ex);
        }
    }

    public bool startWrite(Buffer buf, AsyncCallback callback, object state, out bool messageWritten)
    {
        Debug.Assert(_fd != null && _writeEventArgs != null);
        if (_state == StateConnectPending)
        {
            messageWritten = false;
            _writeCallback = callback;
            try
            {
                EndPoint addr = prepareConnect();
                _writeEventArgs.RemoteEndPoint = addr;
                _writeEventArgs.UserToken = state;
                return !_fd.ConnectAsync(_writeEventArgs);
            }
            catch (System.Exception ex)
            {
                throw new Ice.SocketException(ex);
            }
        }

        try
        {
            _writeCallback = callback;
            _writeEventArgs.UserToken = state;
            _writeEventArgs.SetBuffer(buf.b.rawBytes(), buf.b.position(), buf.b.remaining());
            bool completedSynchronously = !_fd.SendAsync(_writeEventArgs);
            messageWritten = true;
            return completedSynchronously;
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            if (Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(_addr, ex);
            }
            throw new Ice.SocketException(ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new Ice.ConnectionLostException(_addr, ex);
        }
    }

    public void finishWrite(Buffer buf)
    {
        if (_fd == null) // Transceiver was closed
        {
            buf.b.position(buf.b.limit()); // Assume all the data was sent for at-most-once semantics.
            return;
        }

        Debug.Assert(_fd != null && _writeEventArgs != null);

        if (_state < StateConnected && _state != StateProxyWrite)
        {
            return;
        }

        try
        {
            if (_writeEventArgs.SocketError != SocketError.Success)
            {
                throw new System.Net.Sockets.SocketException((int)_writeEventArgs.SocketError);
            }
            int ret = _writeEventArgs.BytesTransferred;
            _writeEventArgs.SetBuffer(null, 0, 0);
            if (ret == 0)
            {
                throw new Ice.ConnectionLostException(_addr);
            }

            Debug.Assert(ret > 0);
            buf.b.position(buf.b.position() + ret);

            if (_state == StateProxyWrite)
            {
                _state = toState(_proxy.endWrite(buf));
            }
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            if (Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(_addr, ex);
            }

            throw new Ice.SocketException(ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new Ice.ConnectionLostException(_addr, ex);
        }
    }

    public void close()
    {
        Debug.Assert(_fd != null);
        try
        {
            Network.closeSocket(_fd);
        }
        finally
        {
            _fd = null;
        }
    }

    public void destroy()
    {
        Debug.Assert(_readEventArgs != null && _writeEventArgs != null);
        _readEventArgs.Dispose();
        _writeEventArgs.Dispose();
    }

    public override string ToString() => _desc;

    private EndPoint prepareConnect()
    {
        EndPoint addr = _proxy != null ? _proxy.getAddress() : _addr;
        if (_sourceAddr != null)
        {
            Network.doBind(_fd, _sourceAddr);
        }
        Network.disableLoopbackSynRetransmissions(_fd, addr);
        return addr;
    }

    // Starts a non-blocking connect.
    private void startConnect()
    {
        try
        {
            _fd.Connect(prepareConnect());
        }
        catch (System.Net.Sockets.SocketException ex)
            when (Network.wouldBlock(ex) || ex.SocketErrorCode == SocketError.InProgress)
        {
            // Expected.
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            if (Network.connectionRefused(ex))
            {
                throw new Ice.ConnectionRefusedException(_addr, ex);
            }
            else
            {
                throw new Ice.ConnectFailedException(_addr, ex);
            }
        }
        catch (System.Exception ex)
        {
            throw new Ice.SocketException(ex);
        }
    }

    private int read(ByteBuffer buf)
    {
        int read = 0;
        while (buf.hasRemaining())
        {
            int available = _readAheadEnd - _readAheadPos;
            if (available > 0)
            {
                int count = Math.Min(available, buf.remaining());
                buf.put(_readAheadBuffer, _readAheadPos, count);
                _readAheadPos += count;
                read += count;
                continue;
            }

            // A short read tells us that there is nothing left to read for now.
            bool shortRead;
            if (buf.remaining() < ReadAheadSize)
            {
                _readAheadBuffer ??= new byte[ReadAheadSize];

                // Read the rest of this message and possibly more with a single system call.
                int ret = receive(_readAheadBuffer, 0, ReadAheadSize);
                _readAheadPos = 0;
                _readAheadEnd = ret;
                shortRead = ret < buf.remaining();
                if (ret == 0)
                {
                    return read;
                }
                if (shortRead)
                {
                    buf.put(_readAheadBuffer, 0, ret);
                    _readAheadPos = ret;
                    read += ret;
                }
            }
            else
            {
                int remaining = buf.remaining();
                int ret = receive(buf.rawBytes(), buf.position(), remaining);
                buf.position(buf.position() + ret);
                read += ret;
                shortRead = ret < remaining;
            }

            if (shortRead)
            {
                return read;
            }
        }
        return read;
    }

    // Returns 0 when the operation would block.
    private int receive(byte[] buffer, int offset, int count)
    {
        Debug.Assert(_fd != null);
        while (true)
        {
            int ret = _fd.Receive(buffer, offset, count, SocketFlags.None, out SocketError error);
            if (error == SocketError.Success)
            {
                return ret > 0 ? ret : throw new Ice.ConnectionLostException(_addr);
            }
            else if (error == SocketError.WouldBlock)
            {
                return 0;
            }
            else if (error != SocketError.Interrupted)
            {
                throwSocketException(error);
            }
        }
    }

    private int write(ByteBuffer buf)
    {
        Debug.Assert(_fd != null);
        int sent = 0;
        while (buf.hasRemaining())
        {
            int ret = _fd.Send(
                buf.rawBytes(),
                buf.position(),
                buf.remaining(),
                SocketFlags.None,
                out SocketError error);
            if (error == SocketError.Success)
            {
                Debug.Assert(ret > 0);
                sent += ret;
                buf.position(buf.position() + ret);
            }
            else if (error == SocketError.WouldBlock)
            {
                return sent;
            }
            else
            {
                throwSocketException(error);
            }
        }
        return sent;
    }

    private void throwSocketException(SocketError error)
    {
        var ex = new System.Net.Sockets.SocketException((int)error);
        if (Network.connectionLost(ex))
        {
            throw new Ice.ConnectionLostException(_addr, ex);
        }
        throw new Ice.SocketException(ex);
    }

    private void ioCompleted(object sender, SocketAsyncEventArgs e)
    {
        switch (e.LastOperation)
        {
            case SocketAsyncOperation.Receive:
                _readCallback(e.UserToken);
                break;
            case SocketAsyncOperation.Send:
            case SocketAsyncOperation.Connect:
                _writeCallback(e.UserToken);
                break;
            default:
                throw new ArgumentException("The last operation completed on the socket was not a receive or send");
        }
    }

    private void init(TcpBufSize bufSize)
    {
        Network.setBlock(_fd, false);
        Network.setTcpBufSize(_fd, bufSize.rcvSize, bufSize.sndSize, _instance);

        _readEventArgs = new SocketAsyncEventArgs();
        _readEventArgs.Completed += new EventHandler<SocketAsyncEventArgs>(ioCompleted);

        _writeEventArgs = new SocketAsyncEventArgs();
        _writeEventArgs.Completed += new EventHandler<SocketAsyncEventArgs>(ioCompleted);
    }

    private int toState(int operation)
    {
        return operation switch
        {
            SocketOperation.Read => StateProxyRead,
            SocketOperation.Write => StateProxyWrite,
            _ => StateProxyConnected,
        };
    }

    private readonly ProtocolInstance _instance;
    private readonly NetworkProxy _proxy;
    private readonly EndPoint _addr;
    private readonly EndPoint _sourceAddr;

    private Socket _fd;
    private int _state;
    private string _desc;

    private SocketAsyncEventArgs _writeEventArgs;
    private SocketAsyncEventArgs _readEventArgs;
    private AsyncCallback _writeCallback;
    private AsyncCallback _readCallback;

    private bool _useSelector;
    private byte[] _readAheadBuffer;
    private int _readAheadPos;
    private int _readAheadEnd;
    private int _readCount; // The maximum number of bytes that finishRead can put in its buffer.

    private const int ReadAheadSize = 8 * 1024;

    private const int StateNeedConnect = 0;
    private const int StateConnectPending = 1;
    private const int StateProxyWrite = 2;
    private const int StateProxyRead = 3;
    private const int StateProxyConnected = 4;
    private const int StateConnected = 5;
}
