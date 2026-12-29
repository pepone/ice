- A Ruby thread that waits for the completion of an invocation no longer blocks the other threads of the Ruby program,
  and you can now interrupt this wait, for example with `Timeout.timeout` or `Thread#raise`.
- Improved the performance of synchronous invocations: the Ruby mapping now marshals parameters directly into the request
  and unmarshals results directly from the reply.
