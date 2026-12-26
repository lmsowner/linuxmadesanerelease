/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

// Copyright (c) 2026 LMS Developer. See LICENSE.
(() => {
    const canvas = document.querySelector('canvas[data-app]');
    const status = document.querySelector('[role=status]');
    const context = canvas.getContext('2d', { alpha: false });
    const socket = new WebSocket('wss://' + location.host + '/application-workspace/web/' +
        canvas.dataset.app + '/socket', ['lms-web', canvas.dataset.ticket]);
    delete canvas.dataset.ticket;
    socket.binaryType = 'arraybuffer';
    const buttons = Object.fromEntries(Array.from(document.querySelectorAll('[data-command]'),
        button => [button.dataset.command, button]));
    let busy = false, latest, started = false, error, timer, previousSize;
    let canBack = false, canForward = false, navigating = false;
    function updateButtons() {
        const unavailable = navigating || !started || socket.readyState !== WebSocket.OPEN;
        buttons.back.disabled = unavailable || !canBack;
        buttons.forward.disabled = unavailable || !canForward;
        buttons.reload.disabled = unavailable;
    }
    function feedback(text) {
        status.textContent = status.title = text;
    }
    function send(Kind, params = {}) {
        if (socket.readyState !== WebSocket.OPEN || socket.bufferedAmount >= 65536) return false;
        socket.send(JSON.stringify({ Kind, ...params }));
        return true;
    }
    function resize() {
        timer = null;
        const X = canvas.clientWidth, Y = canvas.clientHeight;
        if (!X || !Y || (previousSize?.X === X && previousSize.Y === Y)) return;
        if (send('size', { X, Y, FrameAck:true })) previousSize = { X, Y };
        else if (socket.readyState === WebSocket.OPEN) timer = setTimeout(resize, 120);
    }
    // The launcher uses resizeTo, so remember the whole window, including its
    // frame. Canvas dimensions would lose the toolbar height on each reopen.
    let sizeTimer;
    function rememberSize() {
        clearTimeout(sizeTimer);
        const {outerWidth: width, outerHeight: height} = window;
        if (!canvas.dataset.sizeKey || width < 240 || height < 150 || document.fullscreenElement) return;
        try { localStorage.setItem(canvas.dataset.sizeKey, JSON.stringify({width, height})); }
        catch { /* Private browsing can disable persistent storage. */ }
    }
    window.addEventListener('resize', () => {
        clearTimeout(sizeTimer);
        sizeTimer = setTimeout(rememberSize, 250);
    });

    // Limit capture restarts during a drag, but keep reflowing while the window is moving.
    const observer = new ResizeObserver(() => {
        if (!timer) timer = setTimeout(resize, 120);
    });
    socket.onopen = () => { resize(); observer.observe(canvas); };
    const events = document.querySelector('[data-events]');
    const allow = events.querySelector('[data-allow-service]');
    const dismiss = events.querySelector('[data-dismiss]');
    const notice = events.querySelector('[aria-live]');
    dismiss.onclick = () => { events.hidden = true; canvas.focus({preventScroll:true}); };
    function showService({service, offer}) {
        events.hidden = false;
        allow.hidden = !offer;
        if (!offer) {
            notice.textContent = 'Workspace blocked a service needed for live updates. Ask the publisher to check the additional services for this app.';
            return;
        }
        notice.textContent = 'Live updates need ' + service +
            '. Allow this whole service for all users of this app? Current sessions for this app will close.';
        allow.onclick = async () => {
            if (allow.disabled) return;
            allow.disabled = dismiss.disabled = true;
            notice.textContent = 'Saving access to ' + service + '…';
            const body = new FormData(events);
            body.set('offer', offer);
            try {
                const r = await fetch('/application-workspace/web/' + canvas.dataset.app + '/event-service',
                    {method:'POST', body, redirect:'error'});
                if (r.status === 204) {
                    notice.textContent = 'Saved. Reopening the app…';
                    events.requestSubmit();
                    return;
                }
                notice.textContent = 'Access could not be saved. Open the app again from Workspace to check access.';
            } catch {
                notice.textContent = 'Could not confirm the change. Check the app in Workspace before trying again.';
            }
            allow.hidden = true;
            dismiss.disabled = false;
        };
    }
    socket.onclose = () => {
        buttons.end.disabled = true;
        if (!allow.disabled) events.hidden = true;
        observer.disconnect();
        clearTimeout(timer);
        canvas.width = canvas.width;
        feedback(error || (started ? 'Session ended. Reopen the app from Workspace.' :
            'Unable to open this app. Check its address, certificate and access, or close another web window.'));
        updateButtons();
    };
    socket.onmessage = async ({data}) => {
        if (typeof data === 'string') {
            const message = JSON.parse(data);
            if (message.liveUpdatesBlocked) {
                showService(message);
                return;
            }
            if (message.origin) {
                const address = document.querySelector('[data-location]');
                address.title = address.textContent = message.origin;
                return;
            }
            if ('canBack' in message) {
                ({ canBack, canForward } = message);
                updateButtons();
                return;
            }
            if (message.navigation) {
                navigating = false;
                updateButtons();
            }
            if (message.error) error = message.error;
            feedback(message.error || message.warning || message.navigation);
            return;
        }
        // Bound the server's outstanding images even when the connection is
        // slow. Acknowledge superseded frames too, independently of rendering.
        if (socket.readyState !== WebSocket.OPEN) return;
        socket.send('{"Kind":"received"}');
        latest = data;
        if (busy) return;
        busy = true;
        try {
            while (latest) {
                const frame = latest;
                latest = null;
                const image = await createImageBitmap(new Blob([frame], {type:'image/jpeg'}));
                if (socket.readyState !== WebSocket.OPEN) { image.close(); break; }
                if (canvas.width !== image.width || canvas.height !== image.height) {
                    canvas.width = image.width;
                    canvas.height = image.height;
                }
                context.drawImage(image, 0, 0);
                image.close();
                if (!started) {
                    started = true;
                    updateButtons();
                    canvas.focus({preventScroll:true});
                    if (status.textContent.startsWith('Opening')) status.textContent = 'Private session';
                }
            }
        } catch { socket.close(); }
        finally { busy = false; }
    };
    function leave(end) {
        rememberSize();
        if (end) socket.close(4001, 'end');
        else socket.close(1000, 'detach');
    }
    window.addEventListener('pagehide', () => leave(false));
    function navigate(command) {
        if (buttons[command].disabled) return;
        if (!send(command)) {
            feedback('Connection busy. Try again.');
            return;
        }
        navigating = true;
        updateButtons();
        feedback(command === 'reload' ? 'Reloading…' : 'Loading…');
        canvas.focus({preventScroll:true});
    }
    for (const name of ['back','forward','reload']) buttons[name].onclick = () => navigate(name);
    buttons.close.onclick = () => { leave(false); window.close(); };
    buttons.end.onclick = () => { leave(true); window.close(); };
    // Reload the app inside its session. Reloading the viewer would resubmit its launch form.
    window.addEventListener('keydown', e => {
        if (e.isComposing || e.altKey) return;
        if (e.key !== 'F5' && !((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'r')) return;
        e.preventDefault();
        e.stopPropagation();
        if (!e.repeat) navigate('reload');
    }, true);
    function position(e) {
        // While a new frame is on the way the previous one is centered without stretching.
        const rect = canvas.getBoundingClientRect();
        const scale = Math.min(rect.width / canvas.width, rect.height / canvas.height);
        return {
            X: Math.floor((e.clientX - rect.left - rect.width / 2) / scale + canvas.width / 2),
            Y: Math.floor((e.clientY - rect.top - rect.height / 2) / scale + canvas.height / 2)
        };
    }
    // Send touch gestures to Chromium so it can distinguish a tap, a swipe and a
    // nested scrolling panel. One primary finger owns the gesture until release.
    let move, touch, pendingMove;
    function flushMove() {
        if (move) cancelAnimationFrame(move);
        move = null;
        const e = pendingMove;
        pendingMove = null;
        if (e) send(e.pointerType === 'touch' ? 'touchMove' : 'move', position(e));
    }
    canvas.onpointermove = e => {
        if (e.pointerType === 'touch' && touch !== e.pointerId) return;
        pendingMove = e;
        if (!move) move = requestAnimationFrame(flushMove);
    };
    let last = null, count = 1;
    canvas.onpointerdown = e => {
        if (!e.isPrimary) return;
        const point = position(e);
        if (!started || point.X < 0 || point.X >= canvas.width || point.Y < 0 || point.Y >= canvas.height) return;
        canvas.focus({preventScroll:true});
        canvas.setPointerCapture(e.pointerId);
        flushMove();
        if (e.pointerType === 'touch') {
            if (send('touchStart', point)) touch = e.pointerId;
            return;
        }
        count = last && e.timeStamp - last.timeStamp < 360 && Math.abs(e.clientX-last.clientX) +
            Math.abs(e.clientY-last.clientY) < 5 ? 2 : 1;
        last = count === 2 ? null : e;
        send('down', {...point, Key:e.button===2?'right':'left', Count:count});
    };
    canvas.onpointerup = canvas.onpointercancel = e => {
        if (!canvas.hasPointerCapture(e.pointerId)) return;
        if (e.pointerType === 'touch') {
            if (touch !== e.pointerId) return;
            flushMove();
            send(e.type === 'pointercancel' ? 'touchCancel' : 'touchEnd');
            touch = null;
        } else {
            // Up carries the final coordinates. Never replay an older move after release.
            pendingMove = null;
            flushMove();
            send('up', {...position(e), Key:e.button===2?'right':'left', Count:count});
        }
    };
    canvas.oncontextmenu = e => e.preventDefault();
    let wheel, pointer, dx = 0, dy = 0;
    function flushWheel() {
        wheel = null;
        const X = Math.round(dx), Y = Math.round(dy);
        if (!X && !Y) return;
        const {X:Left, Y:Top} = position(pointer);
        if (send('scroll', {X, Y, Left, Top})) {
            dx -= X;
            dy -= Y;
        }
        if (socket.readyState === WebSocket.OPEN) wheel = requestAnimationFrame(flushWheel);
    }
    canvas.addEventListener('wheel', e => {
        if (e.ctrlKey) return;
        e.preventDefault();
        if (!started) return;
        const scale = e.deltaMode === 2 ? canvas.height : e.deltaMode === 1 ? 30 : 1;
        dx += e.deltaX * scale;
        dy += e.deltaY * scale;
        pointer = e;
        // Send the first delta immediately, then batch at the display rate.
        if (!wheel) flushWheel();
    }, {passive:false});
    const keys = new Map();
    canvas.onkeydown = e => {
        if (e.isComposing || e.metaKey || (e.ctrlKey && e.key.toLowerCase() === 'v')) return;
        if (e.key === 'Escape' && e.shiftKey) {
            document.querySelector('[data-command=close]').focus(); return;
        }
        const printable = [...e.key].length === 1;
        if (!printable && !/^(Tab|Enter|Backspace|Delete|Escape|Shift|Control|Alt|ArrowLeft|ArrowRight|ArrowUp|ArrowDown|Home|End|PageUp|PageDown|Insert)$/.test(e.key)) return;
        e.preventDefault();
        if (printable && (e.key === '+' || e.key.charCodeAt(0) > 126)) send('text', {Key:e.key});
        else {
            keys.set(e.code,e.key);
            send('press', { Key:e.key });
        }
    };
    canvas.onkeyup = e => {
        if (keys.has(e.code)) send('release', {Key:keys.get(e.code)});
        keys.delete(e.code);
    };
    canvas.onblur = () => {
        for (const Key of keys.values()) send('release', {Key});
        keys.clear();
    };
    canvas.onpaste = e => {
        e.preventDefault();
        const Key = e.clipboardData.getData('text/plain');
        if (Key && Key.length <= 1024) send('text', { Key });
        else status.textContent = 'Paste up to 1,024 characters of plain text.';
    };
})();
