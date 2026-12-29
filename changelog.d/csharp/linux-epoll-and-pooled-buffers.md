- Improved the latency, throughput and CPU usage of the `tcp` and `ssl` transports on Linux. The threads of an Ice
  thread pool now wait for I/O with epoll and read and write sockets themselves, like in C++, instead of relying on the
  .NET thread pool. A small request takes about half the time and less than half the CPU time it took before.
- Ice now gets the memory of its message buffers from the shared array pool, which reduces garbage collections, in
  particular with large messages.
