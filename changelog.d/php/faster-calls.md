- Improved the performance of synchronous invocations: the PHP mapping now marshals parameters directly into the request
  and unmarshals results directly from the reply. Sequences of basic types, `sequence<byte>` in particular, are several
  times faster.
