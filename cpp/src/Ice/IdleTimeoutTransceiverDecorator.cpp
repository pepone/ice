// Copyright (c) ZeroC, Inc.

#include "IdleTimeoutTransceiverDecorator.h"

#include <chrono>

using namespace std;
using namespace Ice;
using namespace IceInternal;

namespace
{
    class HeartbeatTimerTask final : public TimerTask
    {
    public:
        HeartbeatTimerTask(const ConnectionIPtr& connection) : _connection(connection) {}

        void runTimerTask() final
        {
            if (auto connection = _connection.lock())
            {
                connection->sendHeartbeat();
            }
            // else nothing to do, the connection is already gone.
        }

    private:
        const weak_ptr<ConnectionI> _connection;
    };

    class IdleCheckTimerTask final : public TimerTask
    {
    public:
        IdleCheckTimerTask(const ConnectionIPtr& connection, const chrono::seconds& idleTimeout)
            : _connection(connection),
              _idleTimeout(idleTimeout)
        {
        }

        void runTimerTask() final
        {
            if (auto connection = _connection.lock())
            {
                connection->idleCheck(_idleTimeout);
            }
            // else nothing to do, the connection is already gone.
        }

    private:
        const weak_ptr<ConnectionI> _connection;
        const chrono::seconds _idleTimeout;
    };
}

void
IdleTimeoutTransceiverDecorator::decoratorInit(const ConnectionIPtr& connection, bool enableIdleCheck)
{
    _heartbeatTimerTask = make_shared<HeartbeatTimerTask>(connection);
    if (enableIdleCheck)
    {
        _idleCheckTimerTask = make_shared<IdleCheckTimerTask>(connection, _idleTimeout);
    }
}

SocketOperation
IdleTimeoutTransceiverDecorator::initialize(Buffer& readBuffer, Buffer& writeBuffer)
{
    return _decoratee->initialize(readBuffer, writeBuffer);
}

IdleTimeoutTransceiverDecorator::~IdleTimeoutTransceiverDecorator()
{
    // _heartbeatTimerTask remains null when the connection creation fails before decoratorInit is called.
    if (_heartbeatTimerTask)
    {
        _timer->cancel(_heartbeatTimerTask);
    }
    disableIdleCheck();
}

void
IdleTimeoutTransceiverDecorator::close()
{
    assert(_heartbeatTimerTask); // close is only called on a connection that completed decoratorInit.
    _timer->cancel(_heartbeatTimerTask);
    disableIdleCheck();
    _decoratee->close();
}

SocketOperation
IdleTimeoutTransceiverDecorator::write(Buffer& buf)
{
    // Canceling and rescheduling the heartbeat for every message is costly. Instead, we only record the time of the
    // last write; isHeartbeatDue reschedules the heartbeat when the timer runs it too early.
    SocketOperation op = _decoratee->write(buf);
    _writeCompleted = op == SocketOperationNone;
    if (_writeCompleted)
    {
        _lastWriteTime = chrono::steady_clock::now();
        if (!_heartbeatScheduled)
        {
            _timer->schedule(_heartbeatTimerTask, chrono::milliseconds(_idleTimeout) / 2);
            _heartbeatScheduled = true;
        }
    }
    return op;
}

#if defined(ICE_USE_IOCP)
bool
IdleTimeoutTransceiverDecorator::startWrite(Buffer& buf)
{
    // startWrite is called right after write returns SocketOperationWrite. The logic in write is sufficient.
    return _decoratee->startWrite(buf);
}

void
IdleTimeoutTransceiverDecorator::finishWrite(Buffer& buf)
{
    _decoratee->finishWrite(buf);
    // We call write after finishWrite, so no need to do anything here.
}

void
IdleTimeoutTransceiverDecorator::startRead(Buffer& buf)
{
    // We always call finishRead or read to actually read the data.
    _decoratee->startRead(buf);
}

void
IdleTimeoutTransceiverDecorator::finishRead(Buffer& buf)
{
    if (_idleCheckEnabled)
    {
        _lastReadTime = chrono::steady_clock::now(); // see read
    }
    _decoratee->finishRead(buf);
}

#endif

SocketOperation
IdleTimeoutTransceiverDecorator::read(Buffer& buf)
{
    if (_idleCheckEnabled)
    {
        // Rescheduling the idle check for every message is costly. Instead, we only record the time of the last read;
        // isIdle reschedules the idle check when the timer runs it too early.
        _lastReadTime = chrono::steady_clock::now();
    }
    return _decoratee->read(buf);
}

#if defined(ICE_USE_EPOLL) || defined(ICE_USE_KQUEUE)
SocketOperation
IdleTimeoutTransceiverDecorator::readAhead(Buffer& buf, byte* extra, size_t extraSize, size_t& extraCount)
{
    if (_idleCheckEnabled)
    {
        _lastReadTime = chrono::steady_clock::now(); // see read
    }
    return _decoratee->readAhead(buf, extra, extraSize, extraCount);
}
#endif

void
IdleTimeoutTransceiverDecorator::enableIdleCheck()
{
    if (!_idleCheckEnabled && _idleCheckTimerTask)
    {
        _lastReadTime = chrono::steady_clock::now();
        _timer->reschedule(_idleCheckTimerTask, _idleTimeout); // isIdle can have rescheduled it concurrently
        _idleCheckEnabled = true;
    }
}

void
IdleTimeoutTransceiverDecorator::disableIdleCheck()
{
    if (_idleCheckEnabled && _idleCheckTimerTask)
    {
        _timer->cancel(_idleCheckTimerTask);
        _idleCheckEnabled = false;
    }
}

void
IdleTimeoutTransceiverDecorator::scheduleHeartbeat()
{
    // Reschedule because the connection establishment may have already written to the connection and scheduled a
    // heartbeat.
    _timer->reschedule(_heartbeatTimerTask, chrono::milliseconds(_idleTimeout) / 2);
    _heartbeatScheduled = true;
    _writeCompleted = true;
    _lastWriteTime = chrono::steady_clock::now();
}

bool
IdleTimeoutTransceiverDecorator::isHeartbeatDue()
{
    _heartbeatScheduled = false;
    if (!_writeCompleted)
    {
        return false; // The completion of the current write schedules the next heartbeat.
    }

    const auto delay = _lastWriteTime + chrono::milliseconds(_idleTimeout) / 2 - chrono::steady_clock::now();
    if (delay > chrono::nanoseconds::zero())
    {
        _timer->reschedule(_heartbeatTimerTask, delay);
        _heartbeatScheduled = true;
        return false;
    }
    return true;
}

bool
IdleTimeoutTransceiverDecorator::isIdle()
{
    if (!_idleCheckEnabled)
    {
        return false;
    }

    const auto delay = _lastReadTime + _idleTimeout - chrono::steady_clock::now();
    if (delay > chrono::nanoseconds::zero())
    {
        _timer->reschedule(_idleCheckTimerTask, delay);
        return false;
    }
    return true;
}
