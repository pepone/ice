// Copyright (c) ZeroC, Inc.

// Default to OpenSSL 3.0.0 compatibility (decimal mmnnpp format)
// Hide deprecated APIs unless the user explicitly wants them
#define OPENSSL_API_COMPAT 30000
#define OPENSSL_NO_DEPRECATED

#include "OpenSSLTransceiverI.h"
#include "Ice/Buffer.h"
#include "Ice/Communicator.h"
#include "Ice/LocalExceptions.h"
#include "Ice/LoggerUtil.h"
#include "Ice/SSL/ConnectionInfo.h"
#include "OpenSSLEngine.h"
#include "SSLEngine.h"
#include "SSLInstance.h"
#include "SSLUtil.h"

#include <openssl/bio.h>
#include <openssl/err.h>
#include <openssl/ssl.h>

#include <cerrno>
#include <mutex>
#include <sys/socket.h>
#include <vector>

using namespace std;
using namespace Ice;
using namespace Ice::SSL;

extern "C"
{
    int Ice_SSL_opensslVerifyCallback(int ok, X509_STORE_CTX* ctx)
    {
        if (X509_STORE_CTX_get0_parent_ctx(ctx))
        {
            // With X509_V_FLAG_EXTENDED_CRL_SUPPORT, OpenSSL also calls this callback while it validates a CRL
            // issuer certificate, with a nested context: a context with a parent and no SSL object. The transceiver
            // handles only the calls made with the connection's own context; here we return OpenSSL's result
            // unchanged. When the CRL issuer is not valid, OpenSSL reports X509_V_ERR_CRL_PATH_VALIDATION_ERROR
            // with the connection's context.
            return ok;
        }

        auto* ssl = reinterpret_cast<::SSL*>(X509_STORE_CTX_get_ex_data(ctx, SSL_get_ex_data_X509_STORE_CTX_idx()));
        auto* p = reinterpret_cast<OpenSSL::TransceiverI*>(SSL_get_ex_data(ssl, 0));
        return p->verifyCallback(ok, ctx);
    }
}

namespace
{
    bool defaultVerificationCallback(bool ok, X509_STORE_CTX*, const Ice::SSL::ConnectionInfoPtr&) { return ok; }

    /// Returns nullptr if SSL_CTX_new fails; the caller is responsible for checking the return value.
    SSL_CTX* defaultSSLContextSelectionCallback(const string&)
    {
        SSL_CTX* defaultSSLContext = SSL_CTX_new(TLS_method());
        if (defaultSSLContext)
        {
            SSL_CTX_set_default_verify_paths(defaultSSLContext);
        }
        return defaultSSLContext;
    }

    // The maximum number of bytes in a TLS record, before encryption.
    constexpr int maxRecordSize = 16 * 1024;

    // OpenSSL makes one system call for each TLS record it sends. SocketWriter is a BIO that sends several records with
    // a single system call when we write a large message.
    class SocketWriter final
    {
    public:
        /// Creates a BIO that writes to the given socket. It doesn't own this socket.
        static BIO* create(SOCKET fd)
        {
            static BIO_METHOD* method = createMethod();
            BIO* bio = method ? BIO_new(method) : nullptr;
            if (bio)
            {
                BIO_set_data(bio, new SocketWriter(fd));
                BIO_set_init(bio, 1);
            }
            return bio;
        }

        /// Tells the BIO whether or not the caller writes another record right after the next one.
        static void setMore(BIO* bio, bool more) { self(bio)->_more = more; }

    private:
        // The BIO holds up to two records. With more, the peer waits longer for the first record, and starts to decrypt
        // the message later.
        static constexpr size_t maxHeld = 2 * (maxRecordSize + 256);

        explicit SocketWriter(SOCKET fd) : _fd(fd) {}

        static SocketWriter* self(BIO* bio) { return static_cast<SocketWriter*>(BIO_get_data(bio)); }

        static BIO_METHOD* createMethod()
        {
            BIO_METHOD* method =
                BIO_meth_new(BIO_get_new_index() | BIO_TYPE_SOURCE_SINK | BIO_TYPE_DESCRIPTOR, "Ice socket writer");
            if (method)
            {
                BIO_meth_set_write(method, [](BIO* bio, const char* data, int size) { return write(bio, data, size); });
                BIO_meth_set_ctrl(
                    method,
                    [](BIO* bio, int cmd, long arg, void* ptr) { return self(bio)->ctrl(cmd, arg, ptr); });
                BIO_meth_set_destroy(
                    method,
                    [](BIO* bio)
                    {
                        delete self(bio);
                        BIO_set_data(bio, nullptr);
                        return 1;
                    });
            }
            return method;
        }

        static int write(BIO* bio, const char* data, int size) noexcept
        {
            BIO_clear_retry_flags(bio);
            int ret = self(bio)->write(data, size);
            if (ret < 0 && IceInternal::wouldBlock())
            {
                BIO_set_retry_write(bio);
            }
            return ret;
        }

        int write(const char* data, int size) noexcept
        {
            if (_held.empty() && !_more)
            {
                return static_cast<int>(send(data, static_cast<size_t>(size)));
            }

            // When we can't send everything, we return -1 and OpenSSL calls us again later with the same record.
            if (!_lastIsHeld)
            {
                try
                {
                    if (_held.empty())
                    {
                        _held.reserve(maxHeld);
                    }
                    _held.insert(_held.end(), data, data + size);
                }
                catch (const std::exception&)
                {
                    errno = ENOMEM;
                    return -1;
                }
                _lastIsHeld = true;
            }

            if (!_more || _held.size() + maxRecordSize > maxHeld)
            {
                while (_sent < _held.size())
                {
                    ssize_t ret = send(_held.data() + _sent, _held.size() - _sent);
                    if (ret < 0)
                    {
                        return -1;
                    }
                    _sent += static_cast<size_t>(ret);
                }

                _sent = 0;
                _held.clear();
                if (!_more)
                {
                    _held.shrink_to_fit(); // Don't keep this memory when the connection is idle.
                }
            }
            _lastIsHeld = false;
            return size;
        }

        ssize_t send(const char* data, size_t size) const noexcept
        {
            ssize_t ret;
            do
            {
                ret = ::send(_fd, data, size, 0);
            } while (ret < 0 && IceInternal::interrupted());
            return ret;
        }

        long ctrl(int cmd, long arg, void* ptr) noexcept
        {
            switch (cmd)
            {
                case BIO_C_SET_FD:
                {
                    _fd = *static_cast<int*>(ptr);
                    return 1;
                }
                case BIO_C_GET_FD:
                {
                    if (ptr)
                    {
                        *static_cast<int*>(ptr) = _fd;
                    }
                    return _fd;
                }
                case BIO_CTRL_GET_CLOSE:
                {
                    return BIO_NOCLOSE;
                }
                case BIO_CTRL_SET_CLOSE:
                {
                    return arg == BIO_NOCLOSE ? 1 : 0;
                }
                case BIO_CTRL_FLUSH: // There is nothing to flush: we hold records only during TransceiverI::write.
                case BIO_CTRL_DUP:
                {
                    return 1;
                }
                default:
                {
                    return 0;
                }
            }
        }

        SOCKET _fd;
        vector<char> _held;      // The records not sent yet.
        size_t _sent{0};         // The number of bytes of _held already sent.
        bool _lastIsHeld{false}; // true when _held includes the record that OpenSSL is writing.
        bool _more{false};
    };
}

IceInternal::NativeInfoPtr
OpenSSL::TransceiverI::getNativeInfo()
{
    return _delegate->getNativeInfo();
}

IceInternal::SocketOperation
OpenSSL::TransceiverI::initialize(IceInternal::Buffer& readBuffer, IceInternal::Buffer& writeBuffer)
{
    if (!_connected)
    {
        IceInternal::SocketOperation status = _delegate->initialize(readBuffer, writeBuffer);
        if (status != IceInternal::SocketOperationNone)
        {
            return status;
        }
        _connected = true;
    }

    if (!_ssl)
    {
        SOCKET fd = _delegate->getNativeInfo()->fd();
        BIO* readBIO = BIO_new_socket(fd, 0);
        BIO* writeBIO = SocketWriter::create(fd);
        if (!readBIO || !writeBIO)
        {
            BIO_free(readBIO);
            BIO_free(writeBIO);
            throw SecurityException(__FILE__, __LINE__, "openssl failure");
        }

        _sslCtx = _localSSLContextSelectionCallback(_incoming ? _adapterName : _host);
        if (!_sslCtx)
        {
            BIO_free(readBIO);
            BIO_free(writeBIO);
            throw SecurityException(__FILE__, __LINE__, "SSL error: the SSL context selection callback returned null");
        }
        _ssl = SSL_new(_sslCtx);
        if (!_ssl)
        {
            BIO_free(readBIO);
            BIO_free(writeBIO);
            throw SecurityException(__FILE__, __LINE__, "openssl failure");
        }
        SSL_set_bio(_ssl, readBIO, writeBIO);

        // By default, OpenSSL makes two system calls to read each record: one for its header, another for its content.
        // With read-ahead, it reads as many bytes as available, up to the size of its buffer.
        SSL_set_read_ahead(_ssl, 1);
        SSL_set_mode(_ssl, SSL_MODE_RELEASE_BUFFERS); // Don't keep this memory when the connection is idle.

        if (!SSL_set_ex_data(_ssl, 0, this))
        {
            throw SecurityException(
                __FILE__,
                __LINE__,
                "SSL transport: error setting ex data:\n" + _engine->sslErrors());
        }
        SSL_set_verify(_ssl, SSL_get_verify_mode(_ssl), Ice_SSL_opensslVerifyCallback);
        // Enable SNI by default for outgoing connections. The SNI host name is always empty for incoming connections.
        if (!_host.empty() && !IceInternal::isIpAddress(_host) && !SSL_set_tlsext_host_name(_ssl, _host.c_str()))
        {
            ostringstream os;
            os << "IceSSL: setting SNI host failed '" << _host << "'";
            throw SecurityException(__FILE__, __LINE__, os.str());
        }

        if (_sslNewSessionCallback)
        {
            _sslNewSessionCallback(_ssl, _incoming ? _adapterName : _host);
        }
    }

    while (!SSL_is_init_finished(_ssl))
    {
        // Clear the error queue before the TLS I/O operation; SSL_get_error requires an empty queue to work reliably.
        ERR_clear_error();
        int ret = _incoming ? SSL_accept(_ssl) : SSL_connect(_ssl);

        if (ret <= 0)
        {
            int sslError = SSL_get_error(_ssl, ret);
            switch (sslError)
            {
                case SSL_ERROR_NONE:
                {
                    assert(SSL_is_init_finished(_ssl));
                    break;
                }
                case SSL_ERROR_ZERO_RETURN:
                {
                    throw ConnectionLostException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                }
                case SSL_ERROR_WANT_READ:
                {
                    return IceInternal::SocketOperationRead;
                }
                case SSL_ERROR_WANT_WRITE:
                {
                    return IceInternal::SocketOperationWrite;
                }
                case SSL_ERROR_SYSCALL:
                {
                    if (IceInternal::interrupted())
                    {
                        break;
                    }

                    if (IceInternal::wouldBlock())
                    {
                        if (SSL_want_read(_ssl))
                        {
                            return IceInternal::SocketOperationRead;
                        }
                        else if (SSL_want_write(_ssl))
                        {
                            return IceInternal::SocketOperationWrite;
                        }

                        break;
                    }

                    // A handshake I/O failure after the delegate lost its fd is a connection loss.
                    if (_delegate->getNativeInfo()->fd() == INVALID_SOCKET || IceInternal::connectionLost() ||
                        IceInternal::getSocketErrno() == 0)
                    {
                        throw ConnectionLostException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                    }
                    else
                    {
                        throw SocketException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                    }
                }
                case SSL_ERROR_SSL:
                {
#if defined(SSL_R_UNEXPECTED_EOF_WHILE_READING)
                    if (SSL_R_UNEXPECTED_EOF_WHILE_READING == ERR_GET_REASON(ERR_peek_error()))
                    {
                        throw ConnectionLostException(__FILE__, __LINE__);
                    }
                    else
                    {
#endif
                        ostringstream os;
                        os << "SSL error occurred for new " << (_incoming ? "incoming" : "outgoing") << " connection:\n"
                           << _delegate->toString() << "\n"
                           << _engine->sslErrors();
                        throw ProtocolException(__FILE__, __LINE__, os.str());
#if defined(SSL_R_UNEXPECTED_EOF_WHILE_READING)
                    }
#endif
                }
                default:
                {
                    // Any other result (e.g. SSL_ERROR_WANT_X509_LOOKUP, SSL_ERROR_WANT_ASYNC or
                    // SSL_ERROR_WANT_RETRY_VERIFY, reachable with a user-supplied SSL_CTX) is not driven by
                    // this event loop. Throw instead of falling through and busy-spinning on the while loop.
                    ostringstream os;
                    os << "SSL error occurred for new " << (_incoming ? "incoming" : "outgoing") << " connection:\n"
                       << _delegate->toString() << "\n"
                       << "SSL_get_error returned " << sslError << " (ret=" << ret << ")\n"
                       << _engine->sslErrors();
                    throw ProtocolException(__FILE__, __LINE__, os.str());
                }
            }
        }
    }

    if (_verificationException)
    {
        rethrow_exception(_verificationException);
    }

    // Retrieve the certificate chain if the verification callback has not already filled it.
    if (!_peerCertificate)
    {
        // When calling on the server side the peer certificate is not included in SSL_get_peer_cert_chain and must be
        // obtained separately using SSL_get1_peer_certificate.
        if (_incoming)
        {
            // SSL_get1_peer_certificate increases the reference count of the certificate before returning it.
            X509* peerCertificate = SSL_get1_peer_certificate(_ssl);
            if (peerCertificate)
            {
                _peerCertificate = peerCertificate;
            }
        }
        else
        {
            STACK_OF(X509)* chain = SSL_get_peer_cert_chain(_ssl);
            if (chain && sk_X509_num(chain) > 0)
            {
                _peerCertificate = X509_dup(sk_X509_value(chain, 0));
            }
        }
    }

    if (!_peerCertificate)
    {
        _engine->verifyPeer(dynamic_pointer_cast<ConnectionInfo>(getInfo(_incoming, _adapterName, "")));
    }
    // else verifyPeer is called from the configured OpenSSL verify callback.

    if (_engine->securityTraceLevel() >= 1)
    {
        Trace out(_instance->logger(), _engine->securityTraceCategory());
        out << "SSL summary for " << (_incoming ? "incoming" : "outgoing") << " connection\n";

        const SSL_CIPHER* cipher = SSL_get_current_cipher(_ssl);
        if (!cipher)
        {
            out << "unknown cipher\n";
        }
        else
        {
            out << "cipher = " << SSL_CIPHER_get_name(cipher) << "\n";
            out << "bits = " << SSL_CIPHER_get_bits(cipher, nullptr) << "\n";
            out << "protocol = " << SSL_get_version(_ssl) << "\n";
        }
        out << toString();
    }

    // OpenSSL can read more than the handshake.
    _delegate->getNativeInfo()->ready(IceInternal::SocketOperationRead, SSL_has_pending(_ssl) == 1);

    return IceInternal::SocketOperationNone;
}

IceInternal::SocketOperation
OpenSSL::TransceiverI::closing(bool initiator, exception_ptr)
{
    // If we are initiating the connection closure, wait for the peer
    // to close the TCP/IP connection. Otherwise, close immediately.
    return initiator ? IceInternal::SocketOperationRead : IceInternal::SocketOperationNone;
}

void
OpenSSL::TransceiverI::close()
{
    if (_ssl)
    {
        // The socket BIO installed in _ssl during initialization caches the fd number. Skip the shutdown
        // notification when the delegate no longer holds this fd.
        if (_delegate->getNativeInfo()->fd() != INVALID_SOCKET)
        {
            int err = SSL_shutdown(_ssl);

            //
            // Call it one more time if it returned 0.
            //
            if (err == 0)
            {
                SSL_shutdown(_ssl);
            }
        }

        SSL_free(_ssl);
        _ssl = nullptr;
    }

    if (_sslCtx)
    {
        SSL_CTX_free(_sslCtx);
        _sslCtx = nullptr;
    }

    if (_peerCertificate)
    {
        X509_free(_peerCertificate);
        _peerCertificate = nullptr;
    }

    _delegate->close();
}

IceInternal::SocketOperation
OpenSSL::TransceiverI::write(IceInternal::Buffer& buf)
{
    if (!_connected)
    {
        return _delegate->write(buf);
    }

    if (buf.i == buf.b.end())
    {
        return IceInternal::SocketOperationNone;
    }

    // The socket BIO installed in _ssl caches the fd number; fail instead of letting OpenSSL use a stale number.
    if (_delegate->getNativeInfo()->fd() == INVALID_SOCKET)
    {
        throw ConnectionLostException(__FILE__, __LINE__);
    }

    BIO* writeBIO = SSL_get_wbio(_ssl);

    while (buf.i != buf.b.end())
    {
        // We write one record at a time. When SSL_write needs to be called again, it's called with the same arguments.
        const auto remaining = buf.b.end() - buf.i;
        const int packetSize = remaining > maxRecordSize ? maxRecordSize : static_cast<int>(remaining);

        if (ERR_peek_error() != 0)
        {
            ERR_clear_error(); // Clear any spurious errors.
        }
        SocketWriter::setMore(writeBIO, remaining > packetSize);
        int ret = SSL_write(_ssl, reinterpret_cast<const void*>(&*buf.i), packetSize);
        if (ret <= 0)
        {
            int sslError = SSL_get_error(_ssl, ret);
            switch (sslError)
            {
                case SSL_ERROR_ZERO_RETURN:
                {
                    throw ConnectionLostException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                }
                case SSL_ERROR_WANT_WRITE:
                {
                    return IceInternal::SocketOperationWrite;
                }
                case SSL_ERROR_SYSCALL:
                {
                    if (IceInternal::interrupted())
                    {
                        continue;
                    }

                    if (IceInternal::wouldBlock())
                    {
                        assert(SSL_want_write(_ssl));
                        return IceInternal::SocketOperationWrite;
                    }

                    if (IceInternal::connectionLost() || IceInternal::getSocketErrno() == 0)
                    {
                        throw ConnectionLostException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                    }
                    else
                    {
                        throw SocketException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                    }
                }
                case SSL_ERROR_SSL:
                {
                    throw ProtocolException(
                        __FILE__,
                        __LINE__,
                        "SSL protocol error during write:\n" + _engine->sslErrors());
                }
                default:
                {
                    // This loop does not handle any other SSL error.
                    ostringstream os;
                    os << "SSL protocol error during write: SSL_get_error returned " << sslError << " (ret=" << ret
                       << ")\n"
                       << _engine->sslErrors();
                    throw ProtocolException(__FILE__, __LINE__, os.str());
                }
            }
        }

        buf.i += ret;
    }
    return IceInternal::SocketOperationNone;
}

IceInternal::SocketOperation
OpenSSL::TransceiverI::read(IceInternal::Buffer& buf)
{
    if (!_connected)
    {
        return _delegate->read(buf);
    }

    if (buf.i == buf.b.end())
    {
        return IceInternal::SocketOperationNone;
    }

    // The socket BIO installed in _ssl caches the fd number; fail instead of letting OpenSSL use a stale number.
    if (_delegate->getNativeInfo()->fd() == INVALID_SOCKET)
    {
        throw ConnectionLostException(__FILE__, __LINE__);
    }

    _delegate->getNativeInfo()->ready(IceInternal::SocketOperationRead, false);

    // It's impossible for packetSize to be more than an Int.
    int packetSize = static_cast<int>(buf.b.end() - buf.i);
    while (buf.i != buf.b.end())
    {
        if (ERR_peek_error() != 0)
        {
            ERR_clear_error(); // Clear any spurious errors.
        }
        int ret = SSL_read(_ssl, reinterpret_cast<void*>(&*buf.i), packetSize);
        if (ret <= 0)
        {
            int sslError = SSL_get_error(_ssl, ret);
            switch (sslError)
            {
                case SSL_ERROR_ZERO_RETURN:
                {
                    throw ConnectionLostException(__FILE__, __LINE__);
                }
                case SSL_ERROR_WANT_READ:
                {
                    return IceInternal::SocketOperationRead;
                }
                case SSL_ERROR_SYSCALL:
                {
                    if (IceInternal::interrupted())
                    {
                        continue;
                    }

                    if (IceInternal::wouldBlock())
                    {
                        assert(SSL_want_read(_ssl));
                        return IceInternal::SocketOperationRead;
                    }

                    if (IceInternal::connectionLost() || IceInternal::getSocketErrno() == 0)
                    {
                        throw ConnectionLostException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                    }
                    else
                    {
                        throw SocketException(__FILE__, __LINE__, IceInternal::getSocketErrno());
                    }
                }
                case SSL_ERROR_SSL:
                {
#if defined(SSL_R_UNEXPECTED_EOF_WHILE_READING)
                    if (SSL_R_UNEXPECTED_EOF_WHILE_READING == ERR_GET_REASON(ERR_peek_error()))
                    {
                        ERR_clear_error();
                        throw ConnectionLostException(__FILE__, __LINE__);
                    }
                    else
                    {
#endif
                        throw ProtocolException(
                            __FILE__,
                            __LINE__,
                            "SSL protocol error during read:\n" + _engine->sslErrors());
#if defined(SSL_R_UNEXPECTED_EOF_WHILE_READING)
                    }
#endif
                }
                default:
                {
                    // This loop does not handle any other SSL error.
                    ostringstream os;
                    os << "SSL protocol error during read: SSL_get_error returned " << sslError << " (ret=" << ret
                       << ")\n"
                       << _engine->sslErrors();
                    throw ProtocolException(__FILE__, __LINE__, os.str());
                }
            }
        }

        buf.i += ret;

        if (packetSize > buf.b.end() - buf.i)
        {
            packetSize = static_cast<int>(buf.b.end() - buf.i);
        }
    }

    //
    // Check if there's still buffered data to read, set the read ready status. OpenSSL can hold records that it has not
    // processed yet, including the beginning of a record. In this last case, the next read waits for more data.
    //
    _delegate->getNativeInfo()->ready(IceInternal::SocketOperationRead, SSL_has_pending(_ssl) == 1);

    return IceInternal::SocketOperationNone;
}

string
OpenSSL::TransceiverI::protocol() const
{
    return _instance->protocol();
}

string
OpenSSL::TransceiverI::toString() const
{
    return _delegate->toString();
}

string
OpenSSL::TransceiverI::toDetailedString() const
{
    return toString();
}

Ice::ConnectionInfoPtr
OpenSSL::TransceiverI::getInfo(bool incoming, string adapterName, string connectionId) const
{
    assert(incoming == _incoming);
    // adapterName is the name of the object adapter currently associated with this connection, while _adapterName
    // represents the name of the object adapter that created this connection (incoming only).

    Ice::ConnectionInfoPtr delegateInfo = _delegate->getInfo(incoming, std::move(adapterName), std::move(connectionId));

    X509* peerCertificate = nullptr;
    if (_peerCertificate)
    {
        peerCertificate = X509_dup(_peerCertificate);
    }

    return make_shared<ConnectionInfo>(std::move(delegateInfo), peerCertificate);
}

void
OpenSSL::TransceiverI::checkSendSize(const IceInternal::Buffer&)
{
}

void
OpenSSL::TransceiverI::setBufferSize(int rcvSize, int sndSize)
{
    try
    {
        _delegate->setBufferSize(rcvSize, sndSize);
    }
    catch (...)
    {
        invalidateBIOFd();
        throw;
    }
}

void
OpenSSL::TransceiverI::invalidateBIOFd() const
{
    if (_ssl && _delegate->getNativeInfo()->fd() == INVALID_SOCKET)
    {
        // The socket BIO installed in _ssl caches the fd number. The delegate no longer holds this fd, so invalidate
        // the BIOs' copies: later TLS I/O — including handshake records written from inside SSL_accept/SSL_connect —
        // fails with EBADF instead of touching a reused descriptor.
        BIO_set_fd(SSL_get_rbio(_ssl), INVALID_SOCKET, BIO_NOCLOSE);
        BIO_set_fd(SSL_get_wbio(_ssl), INVALID_SOCKET, BIO_NOCLOSE);
    }
}

int
OpenSSL::TransceiverI::verifyCallback(int ok, X509_STORE_CTX* ctx)
{
    assert(_remoteCertificateVerificationCallback);
    try
    {
        if (!_peerCertificate)
        {
            // Retrieve the peer certificate if not already set by a previous call to the verification callback.
            STACK_OF(X509)* chain = X509_STORE_CTX_get1_chain(ctx);
            if (chain && sk_X509_num(chain) > 0)
            {
                _peerCertificate = X509_dup(sk_X509_value(chain, 0));
                sk_X509_pop_free(chain, X509_free);
            }
        }
        bool verified = _remoteCertificateVerificationCallback(
            ok,
            ctx,
            dynamic_pointer_cast<ConnectionInfo>(getInfo(_incoming, _adapterName, "")));
        if (!verified)
        {
            // Read the failure reason from the current verification context rather than from
            // SSL_get_verify_result(_ssl), which is only finalized at the end of chain verification and is
            // stale/generic inside this per-certificate callback.
            int result = X509_STORE_CTX_get_error(ctx);
            if (result == X509_V_OK)
            {
                throw SecurityException(
                    __FILE__,
                    __LINE__,
                    "IceSSL: certificate verification failed. The certificate was rejected by the certificate "
                    "validation callback.");
            }
            else
            {
                ostringstream os;
                os << "IceSSL: certificate verification failed:\n" << X509_verify_cert_error_string(result);
                const string msg = os.str();
                if (_engine->securityTraceLevel() >= 1)
                {
                    _instance->logger()->trace(_instance->traceCategory(), msg);
                }
                throw SecurityException(__FILE__, __LINE__, msg);
            }
        }
    }
    catch (...)
    {
        _verificationException = current_exception();
    }
    // Allow the SSL handshake to continue, the transceiver initialization will throw an exception if the verification
    // fails.
    return 1;
}

OpenSSL::TransceiverI::TransceiverI(
    InstancePtr instance,
    IceInternal::TransceiverPtr delegate,
    string adapterName,
    const ServerAuthenticationOptions& serverAuthenticationOptions)
    : _instance(std::move(instance)),
      _engine(dynamic_pointer_cast<OpenSSL::SSLEngine>(_instance->engine())),
      _host(""),
      _adapterName(std::move(adapterName)),
      _incoming(true),
      _delegate(std::move(delegate)),
      _connected(false),
      _peerCertificate(nullptr),
      _ssl(nullptr),
      _sslCtx(nullptr),
      _localSSLContextSelectionCallback(
          serverAuthenticationOptions.serverSSLContextSelectionCallback
              ? serverAuthenticationOptions.serverSSLContextSelectionCallback
              : defaultSSLContextSelectionCallback),
      _remoteCertificateVerificationCallback(
          serverAuthenticationOptions.clientCertificateValidationCallback
              ? serverAuthenticationOptions.clientCertificateValidationCallback
              : defaultVerificationCallback),
      _sslNewSessionCallback(serverAuthenticationOptions.sslNewSessionCallback)
{
}

OpenSSL::TransceiverI::TransceiverI(
    InstancePtr instance,
    IceInternal::TransceiverPtr delegate,
    string host,
    const ClientAuthenticationOptions& clientAuthenticationOptions)
    : _instance(std::move(instance)),
      _engine(dynamic_pointer_cast<OpenSSL::SSLEngine>(_instance->engine())),
      _host(std::move(host)),
      _adapterName(""),
      _incoming(false),
      _delegate(std::move(delegate)),
      _connected(false),
      _peerCertificate(nullptr),
      _ssl(nullptr),
      _sslCtx(nullptr),
      _localSSLContextSelectionCallback(
          clientAuthenticationOptions.clientSSLContextSelectionCallback
              ? clientAuthenticationOptions.clientSSLContextSelectionCallback
              : defaultSSLContextSelectionCallback),
      _remoteCertificateVerificationCallback(
          clientAuthenticationOptions.serverCertificateValidationCallback
              ? clientAuthenticationOptions.serverCertificateValidationCallback
              : defaultVerificationCallback),
      _sslNewSessionCallback(clientAuthenticationOptions.sslNewSessionCallback)
{
}

OpenSSL::TransceiverI::~TransceiverI() = default;
