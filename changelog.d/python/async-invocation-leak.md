- Fixed a memory leak in asynchronous invocations: each call to an `Async` proxy method leaked its future, about 3.5 KB
  per call.
