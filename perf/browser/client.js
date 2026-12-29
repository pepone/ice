// Copyright (c) ZeroC, Inc.

// Runs a client page in headless Chromium, with the options and output of every client program of the suite:
// node client.js ice|grpc --port N ... The browser's processes are this program's descendants.

import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import http from "node:http";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import path from "node:path";
import { options } from "../js/common.js";

// Playwright is not a dependency, because installing it would download a browser: it must be in node_modules or NODE_PATH.
const { chromium } = createRequire(import.meta.url)("playwright");

const framework = process.argv.splice(2, 1)[0];
const o = options();
const home = mkdtempSync(path.join(tmpdir(), "ice-perf-browser-"));

// Chromium on Linux trusts the certificates of the NSS database in the home directory: this one has only the test CA.
if (o.tls) {
    const nssdb = path.join(home, ".pki/nssdb");
    execFileSync("mkdir", ["-p", nssdb]);
    execFileSync("certutil", ["-N", "--empty-password", "-d", `sql:${nssdb}`]);
    execFileSync("certutil", ["-A", "-n", "ice-perf", "-t", "C,,", "-i", `${o.certs}/ca.pem`, "-d", `sql:${nssdb}`]);
}

// The gRPC page comes from the gRPC server. A WebSocket needs no common origin, so the Ice page comes from here.
let origin = `${o.tls ? "https" : "http"}://${o.host}:${o.port}`;
let pages;
if (framework === "ice") {
    pages = http.createServer((request, response) => {
        const file = path.basename(request.url);
        response.writeHead(200, {
            "Content-Type": file.endsWith(".js") ? "text/javascript" : "text/html",
            "Cross-Origin-Opener-Policy": "same-origin",
            "Cross-Origin-Embedder-Policy": "require-corp",
        });
        response.end(readFileSync(new URL(`build/www/${file}`, import.meta.url)));
    });
    await new Promise(resolve => pages.listen(0, "127.0.0.1", resolve));
    origin = `http://127.0.0.1:${pages.address().port}`;
}

/// A page that Playwright doesn't manage. Playwright subscribes to the network events of its own pages, so the browser would
/// send it a message for every request and every WebSocket frame, which costs more than the calls. This page has only its
/// console events on.
async function openPage(browser, onConsole) {
    const session = await browser.newBrowserCDPSession();
    const { targetId } = await session.send("Target.createTarget", {
        url: "about:blank",
    });
    const { sessionId } = await session.send("Target.attachToTarget", {
        targetId,
        flatten: false,
    });
    const pending = new Map();
    let id = 0;
    let loaded;
    session.on("Target.receivedMessageFromTarget", event => {
        const message = JSON.parse(event.message);
        if (event.sessionId !== sessionId) {
            return;
        }
        if (message.method === "Runtime.consoleAPICalled") {
            onConsole(String(message.params.args[0]?.value));
        } else if (message.method === "Page.loadEventFired") {
            loaded?.();
        } else if (pending.has(message.id)) {
            pending.get(message.id)(message);
            pending.delete(message.id);
        }
    });
    async function send(method, params = {}) {
        const reply = new Promise(resolve => pending.set(++id, resolve));
        await session.send("Target.sendMessageToTarget", {
            sessionId,
            message: JSON.stringify({ id, method, params }),
        });
        const { error, result } = await reply;
        if (error) {
            throw new Error(`${method}: ${error.message}`);
        }
        return result;
    }
    await send("Runtime.enable");
    await send("Page.enable");
    return {
        async goto(url) {
            const load = new Promise(resolve => (loaded = resolve));
            await send("Page.navigate", { url });
            await load;
            await send("Page.disable");
        },
        async evaluate(f, argument) {
            const expression = `(${f})(${JSON.stringify(argument)})`;
            const reply = await send("Runtime.evaluate", {
                expression,
                awaitPromise: true,
                returnByValue: true,
            });
            if (reply.exceptionDetails) {
                throw new Error(reply.exceptionDetails.exception?.description ?? reply.exceptionDetails.text);
            }
            return reply.result.value;
        },
    };
}

const env = { ...process.env, HOME: home, CHROMIUM_KEEP_HOME: "1" };
const browser = await chromium.launch({ env });
let failed = false;
try {
    const page = await openPage(browser, text => {
        console.log(text);
        if (text === "START" && process.env.PERF_BROWSER_INFO) {
            // Connections to the server that belong to the browser.
            const out = execFileSync("ss", ["-Htn", "state", "established", `dport = :${o.port}`]).toString();
            console.error(`connections ${out.trim().split("\n").filter(Boolean).length}`);
        }
    });
    await page.goto(`${origin}/${framework}.html`);
    if (process.env.PERF_BROWSER_INFO) {
        console.error(
            JSON.stringify(
                await page.evaluate(() => {
                    let step = Infinity;
                    for (let i = 0, last = performance.now(); i < 200000; ++i) {
                        const now = performance.now();
                        if (now > last) {
                            step = Math.min(step, now - last);
                        }
                        last = now;
                    }
                    return {
                        crossOriginIsolated,
                        resolution_us: step * 1000,
                        agent: navigator.userAgent,
                    };
                }),
            ),
        );
    }
    if (process.env.PERF_BROWSER_IDLE) {
        // Measures the page without calls.
        await page.evaluate(async s => {
            console.log("START");
            await new Promise(resolve => setTimeout(resolve, s * 1000));
            console.log("END");
            console.log(JSON.stringify({ calls: 1, elapsed_s: s, p50_us: 0, p99_us: 0 }));
        }, o.seconds);
    } else {
        await page.evaluate(o => run(o), o);
    }
    if (process.env.PERF_BROWSER_INFO) {
        const protocol = await page.evaluate(() => performance.getEntriesByType("resource").at(-1)?.nextHopProtocol);
        console.error(`last resource protocol ${protocol}`);
    }
} catch (e) {
    console.error(e);
    failed = true;
} finally {
    // Pausing this program at END doesn't pause the browser: it must not exit while its memory is read.
    await new Promise(resolve => setTimeout(resolve, 300));
    await browser.close();
    pages?.close();
    pages?.closeAllConnections();
    rmSync(home, { recursive: true, force: true });
}
process.exit(failed ? 1 : 0);
