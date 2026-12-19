/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

// The CE registry lists only live viewers for this browser binding. Never store tickets or viewer URLs.
(() => {
    const list = document.querySelector('[data-open-windows]');
    if (!list) return;
    const view = document.querySelector('meta[name="ce-view"]');
    if (view) window.name = view.dataset.target;
    const signals = typeof BroadcastChannel === 'function' ? new BroadcastChannel('lms-window-list') : null;
    const opening = new Map();
    let windows = [], signature, timer, checking = false;
    const key = (host, item) => host + ':' + item;
    const matching = form => windows.find(w => w.host === form.elements.host.value && w.item === form.elements.namedItem('item').value);
    const showMessage = text => {
        const out = document.querySelector('#window-message') || document.querySelector('.native-notice #status');
        if (out) out.textContent = text;
    };
    function focusWindow(target, onBlank, features) {
        if (target === window.name) return true;
        const ref = window.open('', target, features);
        if (!ref) { showMessage('Allow pop-up windows for LMS to switch applications.'); return false; }
        try {
            // Browsers sometimes isolate a named window in another window group.
            if (ref.location.href === 'about:blank') {
                // Registry removal can trail a closed viewer. Opening a second popup
                // in the same click would be blocked by the browser.
                if (onBlank && ref.opener === window) onBlank(ref);
                else ref.close();
                return false;
            }
            if (ref.location.origin !== location.origin || !ref.location.pathname.startsWith('/application-workspace/viewer/')) return false;
            ref.focus();
            showMessage('');
            return true;
        } catch { return false; }
    }
    function update(rows) {
        windows = rows || [];
        for (const w of windows) opening.delete(key(w.host,w.item));
        for (const form of document.querySelectorAll('.native-content form[target="_blank"]')) {
            if (matching(form)) form.querySelector('.ui-button-label').textContent='Switch to window';
        }
        const next = JSON.stringify(windows);
        if (next === signature) return;
        signature = next;
        list.replaceChildren();
        for (const w of windows) {
            const b = document.createElement('button');
            b.type='button';
            b.className='ui-button glass-button glass-button-toolbar';
            b.textContent = w.name + (windows.some(x=>x.name===w.name && x.machine!==w.machine) ? ' · '+w.machine : '');
            b.title = w.name + ' · ' + w.machine;
            b.dataset.window = w.target;
            if (w.target===window.name) b.setAttribute('aria-current','true');
            b.addEventListener('click',()=>{
                if (!focusWindow(w.target)) {
                    showMessage('Switch using your system window switcher, or reopen a closed window from Applications.');
                    refresh();
                }
            });
            list.append(b);
        }
        list.parentElement.hidden = windows.length < (view ? 2 : 1);
    }
    async function refresh() {
        if (checking || !list.isConnected) return;
        checking = true;
        try {
            const res = await fetch('/application-workspace/windows',{redirect:'error',cache:'no-store'});
            update(res.ok ? await res.json() : []);
        } catch { update([]); }
        finally { checking = false; }
    }
    function launch(e, form) {
        const active = matching(form);
        const id = key(form.elements.host.value,form.elements.namedItem('item').value);
        const pending = opening.get(id);
        if (pending && !pending.closed) { e.preventDefault(); pending.focus(); return; }
        const width=Math.max(360,Math.min(1280,screen.availWidth-80));
        const height=Math.max(280,Math.min(780,screen.availHeight-100));
        const features = 'popup=yes,resizable=yes,width='+width+',height='+height;
        let replacement;
        if (active && focusWindow(active.target, ref => { replacement = ref; }, features)) { e.preventDefault(); return; }
        const popup = replacement || (window.lmsTerminalWindow?.openPopupWindow
            ? window.lmsTerminalWindow.openPopupWindow('about:blank','_blank',width,height)
            : window.open('about:blank','_blank',features));
        // Retain the original native form submission as the browser's tab fallback.
        if (!popup) { showMessage('Allow pop-ups for LMS to open separate windows.'); return; }
        e.preventDefault();
        popup.opener = null;
        popup.document.title = 'Opening application…';
        popup.document.body.textContent = 'Opening application…';
        const copy = popup.document.importNode(form,true);
        const admin=copy.elements.namedItem('asAdmin');
        if (admin) admin.checked=form.elements.namedItem('asAdmin').checked;
        copy.removeAttribute('target');
        copy.removeAttribute('rel');
        copy.action = form.action;
        copy.hidden = true;
        popup.document.body.append(copy);
        opening.set(id,popup);
        setTimeout(()=>{if(opening.get(id)===popup)opening.delete(id);},15000);
        copy.requestSubmit(copy.querySelector('button[value="open"]'));
    }
    function changed() {
        signals?.postMessage('refresh');
        refresh();
    }
    if (signals) signals.onmessage=()=>{ clearTimeout(timer);timer=setTimeout(refresh,160); };
    addEventListener('focus',refresh);
    addEventListener('pagehide',()=>{if(view)signals?.postMessage('refresh');});
    if (view) {
        changed();
        const poll=setInterval(()=>{ if (!list.isConnected) clearInterval(poll); else if (!document.hidden) refresh(); },12000);
    } else refresh();
    window.lmsAppWindows = {launch,update,changed};
})();
