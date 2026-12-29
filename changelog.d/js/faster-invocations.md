- Improved the performance of invocations in Node.js. The runtime now reuses message buffers, reads large messages
  without copying them, and sends concurrent small requests with a single system call.

- Improved the performance of the `ws` and `wss` transports in Node.js, in particular for large messages. They now
  implement the WebSocket protocol directly over a TCP or TLS socket. An application that installs a global undici
  dispatcher, for example to connect through a proxy, still uses the `WebSocket` class of Node.js. The first call to
  `fetch` also installs a global dispatcher.
