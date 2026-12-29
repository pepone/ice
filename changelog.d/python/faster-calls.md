- Improved the performance of calls that send or return a sequence of bytes. Ice for Python read each received sequence
  one byte at a time, and copied parameters and results more often than needed. An echo of 10 MB over a loopback TCP
  connection is now about 9 times faster, and an echo of 100 KB more than 5 times faster.
