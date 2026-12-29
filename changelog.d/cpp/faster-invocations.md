- Improved the performance of invocations, especially on Linux: a synchronous invocation now usually takes less than half
  the time and CPU it took before, and messages of 1 MB and more no longer cause the system to release and clear memory
  for each message. The latency of small messages is also more regular when several threads share a connection.
