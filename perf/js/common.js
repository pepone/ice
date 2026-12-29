// Copyright (c) ZeroC, Inc.

export function options() {
    const o = {
        host: "127.0.0.1",
        port: 0,
        tls: 0,
        certs: "certs",
        payload: 0,
        threads: 1,
        connections: 1,
        seconds: 1,
        warmup: 0.3,
    };
    for (let i = 2; i + 1 < process.argv.length; i += 2) {
        const name = process.argv[i].slice(2);
        o[name] = typeof o[name] === "string" ? process.argv[i + 1] : Number(process.argv[i + 1]);
    }
    return o;
}

/// Closed loop: each "thread" is an async function that issues its next call when the previous one completes.
/// call(thread) checks the reply.
export async function runClient(o, call) {
    let ready = 0;
    let allReady;
    let go;
    const allReadyPromise = new Promise(resolve => (allReady = resolve));
    const goPromise = new Promise(resolve => (go = resolve));
    let stop = 0;

    async function work(t) {
        const end = performance.now() + o.warmup * 1000;
        do {
            await call(t);
        } while (performance.now() < end);
        const samples = [];
        if (++ready === o.threads) {
            allReady();
        }
        await goPromise;
        let begin = performance.now();
        do {
            await call(t);
            const now = performance.now();
            samples.push((now - begin) * 1000);
            begin = now;
        } while (begin < stop);
        return samples;
    }

    const threads = [];
    for (let t = 0; t < o.threads; ++t) {
        threads.push(work(t));
    }
    // A failed call rejects its loop before every loop is ready.
    await Promise.race([allReadyPromise, Promise.all(threads)]);
    console.log("START");
    const start = performance.now();
    stop = start + o.seconds * 1000;
    go();
    const all = await Promise.all(threads);
    const elapsed = (performance.now() - start) / 1000;
    console.log("END");

    const s = Float64Array.from(all.flat()).sort();
    const pct = p => Number(s[Math.min(s.length - 1, Math.floor(p * s.length))].toFixed(2));
    console.log(
        JSON.stringify({
            calls: s.length,
            elapsed_s: elapsed,
            p50_us: pct(0.5),
            p99_us: pct(0.99),
        }),
    );
}
