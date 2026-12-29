- Improved the latency, the throughput and the memory usage of connections. Ice now receives a small message over TCP
  with a single system call, reuses the buffers of the replies it sent, encrypts several SSL/TLS records per socket
  write, and no longer reschedules the idle timeout timers for each message.
