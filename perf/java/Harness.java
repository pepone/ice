// Copyright (c) ZeroC, Inc.

import java.util.Arrays;
import java.util.concurrent.CountDownLatch;

/** Command-line options and the closed-loop client, shared by the Ice and gRPC programs. */
final class Harness {
    interface Call {
        /** Makes one call on the given thread and checks the reply. */
        void run(int thread) throws Exception;
    }

    String host = "127.0.0.1";
    int port;
    boolean tls;
    String certs = "certs";
    int payload;
    int threads = 1;
    int connections = 1;
    double seconds = 1;
    double warmup = 1;

    Harness(String[] args) {
        for (int i = 0; i + 1 < args.length; i += 2) {
            String value = args[i + 1];
            switch (args[i]) {
                case "--host" -> host = value;
                case "--port" -> port = Integer.parseInt(value);
                case "--tls" -> tls = !"0".equals(value);
                case "--certs" -> certs = value;
                case "--payload" -> payload = Integer.parseInt(value);
                case "--threads" -> threads = Integer.parseInt(value);
                case "--connections" -> connections = Integer.parseInt(value);
                case "--seconds" -> seconds = Double.parseDouble(value);
                case "--warmup" -> warmup = Double.parseDouble(value);
                default -> throw new IllegalArgumentException("unknown option " + args[i]);
            }
        }
    }

    byte[] newPayload() {
        var bytes = new byte[payload];
        Arrays.fill(bytes, (byte) 0x5a);
        return bytes;
    }

    /** Closed loop: each thread issues its next call when the previous one returns. */
    void runClient(Call call) throws InterruptedException {
        var ready = new CountDownLatch(threads);
        var go = new CountDownLatch(1);
        var samples = new float[threads][];
        var stop = new long[1];
        var workers = new Thread[threads];
        for (int i = 0; i < threads; ++i) {
            final int t = i;
            workers[t] = new Thread(() -> {
                try {
                    long warmupEnd = System.nanoTime() + (long) (warmup * 1e9);
                    do {
                        call.run(t);
                    } while (System.nanoTime() < warmupEnd);
                    var mine = new float[1 << 16];
                    int n = 0;
                    ready.countDown();
                    go.await();
                    long begin = System.nanoTime();
                    do {
                        call.run(t);
                        long end = System.nanoTime();
                        if (n == mine.length) {
                            mine = Arrays.copyOf(mine, 2 * n);
                        }
                        mine[n++] = (end - begin) / 1000f;
                        begin = end;
                    } while (begin < stop[0]);
                    samples[t] = Arrays.copyOf(mine, n);
                } catch (Throwable ex) {
                    ex.printStackTrace();
                    Runtime.getRuntime().halt(1);
                }
            });
            workers[t].start();
        }
        ready.await();
        System.out.println("START");
        long start = System.nanoTime();
        stop[0] = start + (long) (seconds * 1e9);
        go.countDown();
        for (Thread worker : workers) {
            worker.join();
        }
        double elapsed = (System.nanoTime() - start) / 1e9;
        System.out.println("END");

        int calls = 0;
        for (float[] s : samples) {
            calls += s.length;
        }
        var all = new float[calls];
        int n = 0;
        for (float[] s : samples) {
            System.arraycopy(s, 0, all, n, s.length);
            n += s.length;
        }
        Arrays.sort(all);
        System.out.println(String.format(
            java.util.Locale.ROOT,
            "{\"calls\":%d,\"elapsed_s\":%.6f,\"p50_us\":%.2f,\"p99_us\":%.2f}",
            calls, elapsed, all[(int) (0.5 * calls)], all[Math.min(calls - 1, (int) (0.99 * calls))]));
    }
}
