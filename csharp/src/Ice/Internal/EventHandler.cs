// Copyright (c) ZeroC, Inc.

namespace Ice.Internal;

public abstract class EventHandler
{
    //
    // Called to start a new asynchronous read or write operation.
    //
    public abstract bool startAsync(int operation, AsyncCallback completedCallback);

    public abstract bool finishAsync(int operation);

    //
    // Called when there's a message ready to be processed.
    //
    public abstract void message(ThreadPoolCurrent current);

    //
    // Called when the event handler is unregistered.
    //
    public abstract void finished(ThreadPoolCurrent current);

    internal int _ready;
    internal int _pending;
    internal int _started;
    internal bool _finish;

    internal bool _hasMoreData;
    internal int _registered;

    // The following fields are used only when the thread pool monitors this handler with its selector. They are
    // protected by the thread pool mutex, except _selectorFd: it's set by the constructor of the handler.
    internal int _selectorFd = -1; // -1 when this handler uses startAsync and finishAsync instead of the selector.
    internal long _selectorKey;
    internal int _selected; // The operations monitored by the selector.
    internal bool _disabled; // True while the thread pool serializes the dispatch of a message.
    internal bool _readyWhileDisabled;
    internal bool _readyQueued; // True when the handler is in the thread pool's queue of ready handlers.
}
