// Copyright (c) ZeroC, Inc.

#ifndef ICE_TRANSCEIVER_H
#define ICE_TRANSCEIVER_H

#include "EndpointIF.h"
#include "Ice/ConnectionF.h"
#include "Network.h"
#include "TransceiverF.h"

namespace IceInternal
{
    class Buffer;

    class ICE_API Transceiver
    {
    public:
        virtual NativeInfoPtr getNativeInfo() = 0;

        virtual SocketOperation initialize(Buffer&, Buffer&) = 0;
        virtual SocketOperation closing(bool, std::exception_ptr) = 0;

        virtual void close() = 0;
        virtual EndpointIPtr bind();
        virtual SocketOperation write(Buffer&) = 0;
        virtual SocketOperation read(Buffer&) = 0;

#if defined(ICE_USE_EPOLL) || defined(ICE_USE_KQUEUE)
        /// Reads into @p buf like read, and can also read the bytes that follow into @p extra when they are already
        /// available. This saves a system call when these bytes are the remainder of the message or another message.
        /// @param buf The buffer to fill.
        /// @param extra The start of the memory for the additional bytes.
        /// @param extraSize The size of this memory.
        /// @param extraCount Set to the number of bytes read into @p extra. It's always 0 when @p buf is not full.
        /// @return The same value as read.
        /// @remark The default implementation calls read and does not read additional bytes.
        virtual SocketOperation
        readAhead(Buffer& buf, std::byte* extra, std::size_t extraSize, std::size_t& extraCount);
#endif

#if defined(ICE_USE_IOCP)
        virtual bool startWrite(Buffer&) = 0;
        virtual void finishWrite(Buffer&) = 0;
        virtual void startRead(Buffer&) = 0;
        virtual void finishRead(Buffer&) = 0;
#endif

        [[nodiscard]] virtual std::string protocol() const = 0;
        [[nodiscard]] virtual std::string toString() const = 0;
        [[nodiscard]] virtual std::string toDetailedString() const = 0;

        /// @brief Creates a connection info object for this connection.
        /// @param incoming true for an incoming connection, false for an outgoing connection.
        /// @param adapterName The name of the object adapter currently associated with this connection.
        /// @param connectionId The connection ID of this connection.
        /// @return The new connection info.
        [[nodiscard]] virtual Ice::ConnectionInfoPtr
        getInfo(bool incoming, std::string adapterName, std::string connectionId) const = 0;

        virtual void checkSendSize(const Buffer&) = 0;
        virtual void setBufferSize(int, int) = 0;
    };
}

#endif
