/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

// Copyright (c) 2026 LMS Developer. See LICENSE.
// This page never parses application markup. Its only peer is the sandbox it creates.
(() => {
    const status = document.querySelector('[role=status]');
    const root = '/application-workspace/web/';
    const socket = new WebSocket('wss://' + location.host + root + document.body.dataset.app + '/socket',
        ['lms-web', document.body.dataset.ticket]);
    delete document.body.dataset.ticket;
    let frame, link, serial = 0, timeout;
    const requests = new Set();
    const report = () => status.textContent = 'This app could not load completely. Try Compatibility Mode in Workspace.';
    function send(packet) {
        if (socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify(packet));
    }
    function detach() {
        clearTimeout(timeout);
        link?.close();
        link = null;
        frame?.remove();
        frame = null;
        for (const Id of requests) send({Kind:'cancel', Id});
        requests.clear();
    }
    function show(page) {
        detach();
        status.textContent = 'Opening app…';
        timeout = setTimeout(report, 16000);
        frame = document.createElement('iframe');
        frame.sandbox = 'allow-scripts allow-forms';
        frame.referrerPolicy = 'no-referrer';
        frame.title = document.title;
        // Only the fixed bootstrap can be framed. Never navigate the LMS tab to an app URL.
        frame.src = root + 'frame' + new URL(page.url).hash;
        const current = frame;
        current.addEventListener('load', () => {
            if (frame !== current || link) return;
            const channel = new MessageChannel();
            link = channel.port1;
            link.onmessage = ({data}) => {
                if (current !== frame || !data) return;
                if (data.view === 'ready') {
                    clearTimeout(timeout);
                    status.textContent = '';
                } else if (data.view === 'failed') report();
                else if (data.view === 'navigate') {
                    if (typeof data.url !== 'string' || data.url.length > 8192 || !/^https?:\/\//i.test(data.url) ||
                        !URL.canParse(data.url) || !['GET','POST'].includes(data.method)) return report();
                    if (data.method === 'GET') history.pushState({url:data.url}, '');
                    show(data);
                } else if (Number.isSafeInteger(data.Id) && data.Id > 0) {
                    if (data.Kind === 'http' || data.Kind === 'socket') {
                        serial = Math.max(serial, data.Id);
                        requests.add(data.Id);
                    }
                    if (requests.has(data.Id)) send(data);
                }
            };
            current.contentWindow.postMessage({page, start:serial}, '*', [channel.port2]);
        }, {once:true});
        document.body.append(current);
    }
    socket.onmessage = ({data}) => {
        const packet = JSON.parse(data);
        if (packet.entry) {
            history.replaceState({url:packet.entry}, '');
            show({url:packet.entry, method:'GET'});
            return;
        }
        if (!requests.has(packet.id)) return;
        if (packet.done || packet.closed || packet.error) requests.delete(packet.id);
        link?.postMessage(packet);
    };
    socket.onclose = () => {
        detach();
        status.textContent = 'Session ended. Open the app again from Workspace.';
    };
    window.addEventListener('popstate', e => {
        if (socket.readyState === WebSocket.OPEN && e.state?.url) show({url:e.state.url, method:'GET'});
    });
    window.addEventListener('pagehide', () => socket.close());
})();
