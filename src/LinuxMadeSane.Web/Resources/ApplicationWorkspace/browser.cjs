// Copyright (c) 2026 LMS Developer. See LICENSE.
// Runs inside the disposable, networkless container. Each loopback listener
// can reach exactly one Unix socket. HTTP, TLS, WebSockets and SSE stay intact.
'use strict';
const {spawn} = require('node:child_process');
const {globSync, readdirSync} = require('node:fs');
const net = require('node:net');
const {once} = require('node:events');

async function start() {
    const [binary] = globSync('/ms-playwright/chromium_headless_shell-*/chrome-headless-shell-*/chrome-headless-shell');
    if (!binary) throw Error('Chromium unavailable');
    const sockets = readdirSync('/run/lms').filter(name => /^s[0-4]$/.test(name));
    if (!sockets.length) throw Error('No service available');
    await Promise.all(sockets.map(async name => {
        const server = net.createServer(client => {
            const peer = net.connect('/run/lms/' + name);
            const close = () => { client.destroy(); peer.destroy(); };
            client.on('error', close).on('close', close);
            peer.on('error', close).on('close', close);
            client.pipe(peer).pipe(client);
        });
        server.maxConnections = 32;
        server.listen(12000 + Number(name[1]), '127.0.0.1');
        await once(server, 'listening');
    }));
    // Chromium expects its own duplex pipes for Playwright on fd 3/4. Giving
    // it Docker's stdio directly can truncate large screencast messages. Let
    // Node apply backpressure in both directions without a debug TCP port.
    const browser = spawn(binary, process.argv.slice(2), {stdio:['ignore', 2, 2, 'pipe', 'pipe']});
    const stop = () => browser.kill();
    process.stdin.on('end', stop).on('error', stop).pipe(browser.stdio[3].on('error', stop));
    browser.stdio[4].on('error', stop).pipe(process.stdout.on('error', stop));
    browser.on('exit', code => process.exit(code ?? 1));
    browser.on('error', () => process.exit(1));
}
start().catch(() => process.exit(1));
