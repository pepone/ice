// Copyright (c) ZeroC, Inc.

using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Ice.SSL;

#pragma warning disable CA1001 // _sslStream is disposed by destroy.
#pragma warning disable CA2012 // _pendingRead and _pendingWrite are consumed only once.
internal sealed class TransceiverI : Ice.Internal.Transceiver
#pragma warning restore CA1001
{
    public Socket fd() => _delegate.fd();

    public bool enableSelector(Action ready)
    {
        if (_delegate.enableSelector(ready))
        {
            _ready = ready;
            return true;
        }
        return false;
    }

    public int initialize(Ice.Internal.Buffer readBuffer, Ice.Internal.Buffer writeBuffer, ref bool hasMoreData)
    {
        if (!_isConnected)
        {
            int status = _delegate.initialize(readBuffer, writeBuffer, ref hasMoreData);
            if (status != Ice.Internal.SocketOperation.None)
            {
                return status;
            }
            _isConnected = true;
        }

        if (_ready is not null)
        {
            return initializeWithSelector();
        }

        Ice.Internal.Network.setBlock(fd(), true); // SSL requires a blocking socket

        if (_sslStream == null)
        {
            try
            {
                _sslStream = new SslStream(
                    new NetworkStream(_delegate.fd(), ownsSocket: false),
                    leaveInnerStreamOpen: false);
            }
            catch (IOException ex)
            {
                if (Ice.Internal.Network.connectionLost(ex))
                {
                    throw new Ice.ConnectionLostException(peerAddress: null, ex);
                }
                else
                {
                    throw new Ice.SocketException(ex);
                }
            }
            return Ice.Internal.SocketOperation.Connect;
        }

        authenticated();
        return Ice.Internal.SocketOperation.None;
    }

    private int initializeWithSelector()
    {
        if (_sslStream is null)
        {
            _selectorStream = new SelectorStream(_delegate.fd(), _ready);
            _sslStream = new SslStream(_selectorStream, leaveInnerStreamOpen: false);
            startAuthenticate(_ => _ready(), null);
        }
        else
        {
            _selectorStream.resume(Ice.Internal.SocketOperation.Read | Ice.Internal.SocketOperation.Write);
        }

        if (!_writeResult.IsCompleted)
        {
            // When the handshake doesn't wait for the socket, it's running on a .NET thread pool thread, and calls _ready
            // when it completes or waits for the socket.
            int operations = _selectorStream.pendingOperations;
            return operations == Ice.Internal.SocketOperation.None ? Ice.Internal.SocketOperation.Ready : operations;
        }

        finishAuthenticate();
        _selectorStream.handshakeCompleted();
        authenticated();
        return Ice.Internal.SocketOperation.None;
    }

    private void authenticated()
    {
        Debug.Assert(_sslStream.IsAuthenticated);
        _authenticated = true;

        _cipher = _sslStream.NegotiatedCipherSuite.ToString();
        _instance.verifyPeer((ConnectionInfo)getInfo(_incoming, _adapterName, connectionId: ""), ToString());

        if (_instance.securityTraceLevel() >= 1)
        {
            _instance.traceStream(_sslStream, ToString());
        }
    }

    public int closing(bool initiator, Ice.LocalException ex) => _delegate.closing(initiator, ex);

    public void close()
    {
        if (_sslStream != null)
        {
            if (_selectorStream is not null)
            {
                _selectorStream.abort();
                observe(_pendingRead?.AsTask());
                observe(_pendingWrite?.AsTask());
                _pendingRead = null;
                _pendingWrite = null;
            }
            cancelSslHandshake();
            _sslStream.Dispose(); // Disposing the stream also closes the socket.
            _sslStream = null;
        }

        _delegate.close();
    }

    public Ice.Internal.EndpointI bind()
    {
        Debug.Assert(false);
        return null;
    }

    public void destroy()
    {
        _delegate.destroy();
        cancelSslHandshake();
        _sslStream?.Dispose();
        _sslHandshakeCts.Dispose();
    }

    public int write(Ice.Internal.Buffer buf)
    {
        if (_ready is null)
        {
            // Force caller to use async write.
            return buf.b.hasRemaining() ? Ice.Internal.SocketOperation.Write : Ice.Internal.SocketOperation.None;
        }
        else if (!_isConnected)
        {
            return _delegate.write(buf);
        }
        else if (!_authenticated)
        {
            Debug.Assert(!buf.b.hasRemaining());
            return Ice.Internal.SocketOperation.None;
        }

        try
        {
            _selectorStream.resume(Ice.Internal.SocketOperation.Write);
            if (_pendingRead.HasValue && _pendingRead.Value.IsCompleted)
            {
                // The read was waiting to write a TLS control message.
                _ready();
            }

            if (_pendingWrite is null && buf.b.hasRemaining())
            {
                _pendingWrite = _sslStream.WriteAsync(buf.b.rawBytes().AsMemory(buf.b.position(), buf.b.remaining()));
            }
            if (_pendingWrite is ValueTask pendingWrite)
            {
                if (!pendingWrite.IsCompleted)
                {
                    return Ice.Internal.SocketOperation.Write;
                }
                _pendingWrite = null;
                pendingWrite.GetAwaiter().GetResult();
                buf.b.position(buf.b.limit());
            }
            return Ice.Internal.SocketOperation.None;
        }
        catch (System.Exception ex)
        {
            throw toLocalException(ex);
        }
    }

    public int read(Ice.Internal.Buffer buf, ref bool hasMoreData)
    {
        if (_ready is null)
        {
            // Force caller to use async read, unless we've already read the data.
            copyReadAhead(buf, buf.b.remaining());
            return buf.b.hasRemaining() ? Ice.Internal.SocketOperation.Read : Ice.Internal.SocketOperation.None;
        }
        else if (!_isConnected)
        {
            return _delegate.read(buf, ref hasMoreData);
        }
        else if (!_authenticated || !buf.b.hasRemaining())
        {
            return Ice.Internal.SocketOperation.None;
        }

        try
        {
            _selectorStream.resume(Ice.Internal.SocketOperation.Read);
            while (true)
            {
                copyReadAhead(buf, buf.b.remaining());
                if (!buf.b.hasRemaining() && _readAheadPos < _readAheadEnd)
                {
                    hasMoreData = true;
                    return Ice.Internal.SocketOperation.None;
                }

                // There is always a pending read when we wait for the socket to be ready: the SslStream can hold data
                // that it already read from the socket.
                if (_pendingRead is null)
                {
                    _pendingRead = _sslStream.ReadAsync(prepareRead(buf));
                }
                ValueTask<int> pendingRead = _pendingRead.Value;
                if (!pendingRead.IsCompleted)
                {
                    hasMoreData = false;
                    int operation = buf.b.hasRemaining() ?
                        Ice.Internal.SocketOperation.Read : Ice.Internal.SocketOperation.None;
                    return operation | (_selectorStream.pendingOperations & Ice.Internal.SocketOperation.Write);
                }

                if (!buf.b.hasRemaining())
                {
                    // Let the next call get the result, since it can be an exception.
                    hasMoreData = true;
                    return Ice.Internal.SocketOperation.None;
                }

                _pendingRead = null;
                int ret = pendingRead.GetAwaiter().GetResult();
                if (ret == 0)
                {
                    throw new Ice.ConnectionLostException(peerAddress: null);
                }
                if (_readAhead)
                {
                    _readAheadPos = 0;
                    _readAheadEnd = ret;
                }
                else
                {
                    buf.b.position(buf.b.position() + ret);
                }
            }
        }
        catch (System.Exception ex) when (ex is not Ice.LocalException)
        {
            throw toLocalException(ex);
        }
    }

    // Makes sure that the exception of an aborted operation doesn't reach TaskScheduler.UnobservedTaskException.
    private static void observe(Task task) =>
        task?.ContinueWith(
            t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static Ice.LocalException toLocalException(System.Exception ex) =>
        ex switch
        {
            IOException ioException when Ice.Internal.Network.connectionLost(ioException) =>
                new Ice.ConnectionLostException(peerAddress: null, ex),
            IOException ioException when Ice.Internal.Network.timeout(ioException) => new Ice.TimeoutException(),
            IOException => new Ice.SocketException(ex),
            ObjectDisposedException => new Ice.ConnectionLostException(peerAddress: null, ex),
            _ => new Ice.SyscallException(ex)
        };

    // Returns the memory for the next read. When the remainder of the message is large, we read directly into buf.
    // Otherwise, a single read can return the rest of this message and more messages.
    private Memory<byte> prepareRead(Ice.Internal.Buffer buf)
    {
        _readAhead = buf.b.remaining() < ReadAheadSize;
        if (_readAhead)
        {
            _readAheadBuffer ??= new byte[ReadAheadSize];
            return _readAheadBuffer;
        }
        return buf.b.rawBytes().AsMemory(buf.b.position(), buf.b.remaining());
    }

    private void copyReadAhead(Ice.Internal.Buffer buf, int maxCount)
    {
        int count = Math.Min(_readAheadEnd - _readAheadPos, maxCount);
        if (count > 0)
        {
            buf.b.put(_readAheadBuffer, _readAheadPos, count);
            _readAheadPos += count;
        }
    }

    public bool startRead(Ice.Internal.Buffer buf, Ice.Internal.AsyncCallback callback, object state)
    {
        if (!_isConnected)
        {
            return _delegate.startRead(buf, callback, state);
        }

        Debug.Assert(_sslStream != null && _sslStream.IsAuthenticated);

        try
        {
            _readCount = buf.b.remaining();
            if (_readAheadPos < _readAheadEnd)
            {
                _readResult = null;
                return true; // finishRead gets the data from _readAheadBuffer.
            }

            _readResult = _sslStream.ReadAsync(prepareRead(buf)).AsTask();
            if (_readResult.IsCompleted)
            {
                return true;
            }
            _readResult.ContinueWith(
                task => callback(state),
                TaskScheduler.Default);
            return false;
        }
        catch (IOException ex)
        {
            if (Ice.Internal.Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(peerAddress: null, ex);
            }
            if (Ice.Internal.Network.timeout(ex))
            {
                throw new Ice.TimeoutException();
            }
            throw new Ice.SocketException(ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new Ice.ConnectionLostException(peerAddress: null, ex);
        }
        catch (Exception ex)
        {
            throw new Ice.SyscallException(ex);
        }
    }

    public void finishRead(Ice.Internal.Buffer buf)
    {
        if (!_isConnected)
        {
            _delegate.finishRead(buf);
            return;
        }
        else if (_sslStream == null) // Transceiver was closed
        {
            _readResult = null;
            return;
        }

        if (_readResult is null)
        {
            copyReadAhead(buf, _readCount);
            return;
        }

        try
        {
            int ret;
            try
            {
                ret = _readResult.Result;
            }
            catch (AggregateException ex)
            {
                throw ex.InnerException;
            }

            if (ret == 0)
            {
                throw new Ice.ConnectionLostException(peerAddress: null);
            }
            Debug.Assert(ret > 0);
            if (_readAhead)
            {
                _readAheadPos = 0;
                _readAheadEnd = ret;
                copyReadAhead(buf, _readCount); // buf can have more room now than when startRead was called.
            }
            else
            {
                buf.b.position(buf.b.position() + ret);
            }
        }
        catch (Ice.LocalException)
        {
            throw;
        }
        catch (IOException ex)
        {
            if (Ice.Internal.Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(peerAddress: null, ex);
            }
            if (Ice.Internal.Network.timeout(ex))
            {
                throw new Ice.TimeoutException();
            }
            throw new Ice.SocketException(ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new Ice.ConnectionLostException(peerAddress: null, ex);
        }
        catch (Exception ex)
        {
            throw new Ice.SyscallException(ex);
        }
    }

    public bool startWrite(Internal.Buffer buf, Internal.AsyncCallback cb, object state, out bool messageWritten)
    {
        if (!_isConnected)
        {
            return _delegate.startWrite(buf, cb, state, out messageWritten);
        }

        Debug.Assert(_sslStream != null);
        if (!_authenticated)
        {
            messageWritten = false;
            return startAuthenticate(cb, state);
        }

        try
        {
            _writeResult = _sslStream.WriteAsync(buf.b.rawBytes(), buf.b.position(), buf.b.remaining());
            _writeResult.ContinueWith(task => cb(state), TaskScheduler.Default);
            messageWritten = true;
            return false;
        }
        catch (IOException ex)
        {
            if (Ice.Internal.Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(peerAddress: null, ex);
            }
            if (Ice.Internal.Network.timeout(ex))
            {
                throw new Ice.TimeoutException();
            }
            throw new Ice.SocketException(ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new Ice.ConnectionLostException(peerAddress: null, ex);
        }
        catch (Exception ex)
        {
            throw new Ice.SyscallException(ex);
        }
    }

    public void finishWrite(Ice.Internal.Buffer buf)
    {
        if (!_isConnected)
        {
            _delegate.finishWrite(buf);
            return;
        }
        else if (_sslStream == null) // Transceiver was closed
        {
            buf.b.position(buf.b.limit()); // Assume all the data was sent for at-most-once semantics.
            _writeResult = null;
            return;
        }
        else if (!_authenticated)
        {
            finishAuthenticate();
            return;
        }

        Debug.Assert(_writeResult != null);
        try
        {
            try
            {
                _writeResult.Wait();
            }
            catch (AggregateException ex)
            {
                throw ex.InnerException;
            }
            buf.b.position(buf.b.position() + buf.b.remaining());
        }
        catch (IOException ex)
        {
            if (Ice.Internal.Network.connectionLost(ex))
            {
                throw new Ice.ConnectionLostException(peerAddress: null, ex);
            }
            if (Ice.Internal.Network.timeout(ex))
            {
                throw new Ice.TimeoutException();
            }
            throw new Ice.SocketException(ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new Ice.ConnectionLostException(peerAddress: null, ex);
        }
        catch (Exception ex)
        {
            throw new Ice.SyscallException(ex);
        }
    }

    public string protocol() => _delegate.protocol();

    public Ice.ConnectionInfo getInfo(bool incoming, string adapterName, string connectionId)
    {
        Debug.Assert(incoming == _incoming);
        // adapterName is the name of the object adapter currently associated with this connection, while _adapterName
        // represents the name of the object adapter that created this connection (incoming only).

        return new Ice.SSL.ConnectionInfo(
            _delegate.getInfo(incoming, adapterName, connectionId),
            _cipher,
            _sslStream is SslStream sslStream && sslStream.RemoteCertificate is X509Certificate2 remoteCertificate ?
                [remoteCertificate] : [],
            _verified);
    }

    public void checkSendSize(Ice.Internal.Buffer buf) => _delegate.checkSendSize(buf);

    public void setBufferSize(int rcvSize, int sndSize) => _delegate.setBufferSize(rcvSize, sndSize);

    public override string ToString() => _delegate.ToString();

    public string toDetailedString() => _delegate.toDetailedString();

    // Only for use by ConnectorI, AcceptorI.
    internal TransceiverI(
        Instance instance,
        Ice.Internal.Transceiver del,
        string hostOrAdapterName,
        bool incoming,
        SslServerAuthenticationOptions serverAuthenticationOptions)
    {
        _instance = instance;
        _delegate = del;
        _incoming = incoming;
        if (_incoming)
        {
            _adapterName = hostOrAdapterName;
            _serverAuthenticationOptions = serverAuthenticationOptions;
        }
        else
        {
            _host = hostOrAdapterName;
            Debug.Assert(_serverAuthenticationOptions is null);
        }

        _sslStream = null;

        _verifyPeer = _instance.properties().getIcePropertyAsInt("IceSSL.VerifyPeer");
    }

    /// <summary>
    /// If the SSL handshake is in progress, cancel it and wait for it to finish. This is used to ensure that the
    /// SSLStream is not disposed while the handshake is in progress.
    /// </summary>
    private void cancelSslHandshake()
    {
        if (!_verified && _writeResult is not null)
        {
            _sslHandshakeCts.Cancel();
            try
            {
                _writeResult.Wait();
                _writeResult = null;
            }
            catch
            {
            }
        }
        Debug.Assert(_writeResult is null || _writeResult.IsCompleted);
    }

    private bool startAuthenticate(Ice.Internal.AsyncCallback callback, object state)
    {
        try
        {
            if (_incoming)
            {
                _writeResult = _sslStream.AuthenticateAsServerAsync(
                    _serverAuthenticationOptions ??
                    _instance.engine().createServerAuthenticationOptions(validationCallback),
                    _sslHandshakeCts.Token);
            }
            else
            {
                _writeResult = _sslStream.AuthenticateAsClientAsync(
                    _instance.initializationData().clientAuthenticationOptions ??
                    _instance.engine().createClientAuthenticationOptions(validationCallback, _host),
                    _sslHandshakeCts.Token);
            }
            _writeResult.ContinueWith(
                task => callback(state),
                TaskScheduler.Default);
        }
        catch (IOException ex)
        {
            if (Ice.Internal.Network.connectionLost(ex))
            {
                // This situation occurs when connectToSelf is called; the "remote" end closes the socket immediately.
                throw new ConnectionLostException(peerAddress: null, ex);
            }
            throw new SocketException(ex);
        }
        catch (AuthenticationException ex)
        {
            throw new SecurityException(
                _errorDescription.Length == 0 ? "SSL authentication failure." : _errorDescription,
                ex);
        }
        catch (System.Exception ex)
        {
            throw new Ice.SyscallException(ex);
        }

        Debug.Assert(_writeResult != null);
        return false;
    }

    private void finishAuthenticate()
    {
        Debug.Assert(_writeResult != null);
        try
        {
            try
            {
                // If authentication fails the task throws AuthenticationException.
                _writeResult.Wait();
                _verified = true;
                _cipher = _sslStream.NegotiatedCipherSuite.ToString();
            }
            catch (AggregateException ex)
            {
                throw ex.InnerException;
            }
            finally
            {
                _writeResult = null;
            }
        }
        catch (IOException ex)
        {
            if (Ice.Internal.Network.connectionLost(ex))
            {
                // This situation occurs when connectToSelf is called; the "remote" end closes the socket immediately.
                throw new Ice.ConnectionLostException(peerAddress: null);
            }
            throw new Ice.SocketException(ex);
        }
        catch (AuthenticationException ex)
        {
            throw new SecurityException(
                _errorDescription.Length == 0 ? "SSL authentication failure." : _errorDescription,
                ex);
        }
        catch (System.Exception ex)
        {
            throw new Ice.SyscallException(ex);
        }
    }

    private bool validationCallback(
        object sender,
        X509Certificate certificate,
        X509Chain chain,
        SslPolicyErrors policyErrors)
    {
        int errors = (int)policyErrors;
        int traceLevel = _instance.securityTraceLevel();
        string traceCategory = _instance.securityTraceCategory();
        Ice.Logger logger = _instance.logger();
        string message = "";

        if (_incoming && (errors & (int)SslPolicyErrors.RemoteCertificateNotAvailable) != 0 && _verifyPeer <= 1)
        {
            // The client certificate is optional when IceSSL.VerifyPeer = 1, and not required when IceSSL.VerifyPeer = 0.
            // Clear the error to allow the connection to proceed without a client certificate.
            errors &= ~(int)SslPolicyErrors.RemoteCertificateNotAvailable;
        }

        if ((errors & (int)SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            message += ": Remote certificate name mismatch";
        }

        if ((errors & (int)SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            message += ": Remote certificate not available";
        }

        foreach (X509ChainStatus status in chain?.ChainStatus ?? [])
        {
            message += $": {status.StatusInformation}";
        }

        if (errors != 0)
        {
            _errorDescription =
                message.Length > 0 ? $"SSL authentication failure{message}." : "SSL authentication failure.";
            if (traceLevel >= 1)
            {
                logger.trace(traceCategory, _errorDescription);
            }
        }
        return errors == 0;
    }

    private string _errorDescription = "";
    private readonly Instance _instance;
    private readonly Ice.Internal.Transceiver _delegate;
    private readonly string _host = "";
    private readonly string _adapterName = "";
    private readonly bool _incoming;
    private SslStream _sslStream;
    private readonly int _verifyPeer;
    private bool _isConnected;
    private bool _authenticated;
    private Task _writeResult;
    private Task<int> _readResult;
    private int _readCount; // The maximum number of bytes that finishRead can put in its buffer.

    private const int ReadAheadSize = 8 * 1024;
    private byte[] _readAheadBuffer;
    private bool _readAhead; // True when the current read uses _readAheadBuffer.
    private int _readAheadPos;
    private int _readAheadEnd;

    // Used only with a selector, when _ready is not null.
    private Action _ready;
    private SelectorStream _selectorStream;
    private ValueTask<int>? _pendingRead;
    private ValueTask? _pendingWrite;
    private string _cipher = "";
    private bool _verified;
    private readonly SslServerAuthenticationOptions _serverAuthenticationOptions;
    private readonly CancellationTokenSource _sslHandshakeCts = new();
}
