// Copyright (c) ZeroC, Inc.

#include "Transceiver.h"

using namespace std;
using namespace Ice;
using namespace IceInternal;

EndpointIPtr
IceInternal::Transceiver::bind()
{
    assert(false);
    return nullptr;
}

#if defined(ICE_USE_EPOLL) || defined(ICE_USE_KQUEUE)
SocketOperation
IceInternal::Transceiver::readAhead(Buffer& buf, byte*, size_t, size_t& extraCount)
{
    extraCount = 0;
    return read(buf);
}
#endif
