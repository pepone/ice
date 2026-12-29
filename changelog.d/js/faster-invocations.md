- Improved the performance of invocations in Node.js. The runtime now reuses message buffers, reads large messages
  without copying them, and sends concurrent small requests with a single system call.
