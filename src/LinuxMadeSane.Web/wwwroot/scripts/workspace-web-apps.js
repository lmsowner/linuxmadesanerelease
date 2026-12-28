/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

// Copyright (c) 2026 LMS Developer. See LICENSE.
(() => {
    function windowSize(key) {
        let saved;
        try { saved = key && JSON.parse(localStorage.getItem(key)); }
        catch { /* Storage may be blocked or contain an older value. */ }
        const valid = Number.isSafeInteger(saved?.width) && saved.width >= 240 &&
            Number.isSafeInteger(saved?.height) && saved.height >= 150;
        return {
            width: Math.min(valid ? saved.width : 1200, screen.availWidth || 1200),
            height: Math.min(valid ? saved.height : 780, screen.availHeight || 780)
        };
    }

    for (const form of document.querySelectorAll('[data-web-open]')) {
        form.addEventListener('submit', e => {
            if (form.dataset.webOpen !== 'compatibility') return;
            const {width, height} = windowSize(form.dataset.sizeKey);
            const openPopup = window.lmsTerminalWindow?.openPopupWindow;
            const popup = openPopup
                ? openPopup('about:blank', '_blank', width, height)
                : window.open('about:blank', '_blank', 'popup=yes,resizable=yes,width=' + width + ',height=' + height);
            if (!popup) return; // Native new-tab submission remains available.
            // Match the shared helper's outer dimensions on standalone Workspace pages.
            if (!openPopup) {
                try { popup.resizeTo(width, height); } catch { /* Browser controls window sizing. */ }
            }
            e.preventDefault();
            popup.opener = null;
            const copy = popup.document.importNode(form, true);
            copy.removeAttribute('target');
            copy.action = form.action;
            copy.hidden = true;
            popup.document.body.textContent = 'Opening web app…';
            popup.document.body.append(copy);
            copy.submit();
        });
    }
    for (const form of document.querySelectorAll('[data-web-mode]')) {
        const previous = form.elements.namedItem('previous');
        const browser = form.elements.namedItem('browser');
        const modes = [...form.querySelectorAll('[data-mode]')];
        const panel = document.getElementById(modes[0].getAttribute('aria-controls'));
        const message = panel.querySelector('[role=status]');
        const save = panel.querySelector('[type=submit]');
        const setup = panel.querySelector('[data-setup]');
        const retry = panel.querySelector('[data-recheck]');
        const cancel = panel.querySelector('[data-cancel]');
        const tile = form.closest('article');
        const open = tile?.querySelector('[data-web-open]');
        const choice = panel.querySelector('[data-host-choice]');
        const destination = form.elements.namedItem('destination');
        let request, host;
        function describe() {
            const target = !browser.value ? 'Compatibility Mode' : browser.value === 'local' ?
                'Browser Mode through LMS' : 'Browser Mode at ' + host;
            message.textContent = 'Switch to ' + target + ' for everyone? Saving ends current Workspace sessions for this app.';
        }
        destination.addEventListener('change', () => {
            browser.value = destination.value;
            describe();
        });

        function close() {
            request?.abort();
            panel.hidden = true;
            save.disabled = true;
            for (const mode of modes) mode.setAttribute('aria-expanded', 'false');
        }

        async function check() {
            close();
            const pending = request = new AbortController();
            const next = previous.value ? 'compatibility' : 'browser';
            modes.find(m => m.dataset.mode === next).setAttribute('aria-expanded', 'true');
            panel.hidden = false;
            retry.hidden = setup.hidden = save.hidden = choice.hidden = true;
            setup.querySelector('.ui-button-label').textContent = 'Set up in Edge Gateway';
            message.textContent = 'Checking opening mode…';
            try {
                const r = await fetch(form.action, { signal:pending.signal, redirect:'error', cache:'no-store' });
                if (!r.ok) {
                    if (!pending.signal.aborted) message.textContent = await modeError(r);
                    return;
                }
                const info = await r.json();
                if (pending.signal.aborted) return;
                if (info.message) {
                    message.textContent = info.message;
                    if (info.setup) {
                        setup.querySelector('.ui-button-label').textContent = 'Open Docker entries';
                        setup.href = info.setup;
                        setup.hidden = retry.hidden = false;
                    }
                    return;
                }
                if (info.previous !== previous.value) {
                    message.textContent = 'This app changed. Refresh Workspace before switching modes.';
                    return;
                }
                host = info.host;
                browser.value = info.key;
                if (info.route) {
                    destination.options.length = 1;
                    destination.add(new Option(host, info.route));
                    destination.value = 'local';
                    choice.hidden = false;
                } else if (info.setup) {
                    setup.querySelector('.ui-button-label').textContent = 'Optional hostname';
                    setup.href = info.setup;
                    setup.hidden = false;
                }
                describe();
                save.hidden = save.disabled = false;
            } catch {
                if (pending.signal.aborted) return;
                message.textContent = 'Could not check the mode. Check your connection and try again.';
                retry.hidden = false;
            }
        }

        async function modeError(r) {
            if (r.status === 403 || r.status === 401) return 'Access changed. Refresh Workspace or sign in again.';
            if (r.status === 404) return 'This app is no longer published. Refresh Workspace.';
            if ([400,409].includes(r.status)) return (await r.text()).slice(0,180);
            return 'Could not confirm the mode. Refresh Workspace and try again.';
        }

        for (const mode of modes) mode.addEventListener('click', () => {
            if (mode.getAttribute('aria-pressed') === 'true' || mode.getAttribute('aria-expanded') === 'true') close();
            else check();
        });
        retry.addEventListener('click', check);
        form.addEventListener('keydown', e => {
            if (e.key === 'Escape' && !panel.hidden) cancel.click();
        });
        cancel.addEventListener('click', () => {
            close();
            modes.find(m => m.getAttribute('aria-pressed') === 'true').focus();
        });
        form.addEventListener('submit', async e => {
            e.preventDefault();
            if (save.disabled || panel.hidden) return;
            const controls = [...modes, cancel, save, destination];
            for (const control of controls) control.disabled = true;
            const launch = open?.querySelector('button');
            if (launch) launch.disabled = true;
            message.textContent = 'Saving opening mode…';
            try {
                const response = await fetch(form.action, { method:'POST', body:new FormData(form), redirect:'error' });
                if (response.status !== 204) {
                    message.textContent = await modeError(response);
                    save.hidden = true;
                    retry.hidden = false;
                    return;
                }
                previous.value = browser.value;
                const selected = previous.value ? 'browser' : 'compatibility';
                for (const mode of modes) mode.setAttribute('aria-pressed', String(mode.dataset.mode === selected));
                if (open) {
                    open.dataset.webOpen = open.elements.namedItem('opening').value = selected;
                    launch.title = browser.value === 'local' ? 'Open through LMS in a new tab' : host ? 'Open at ' + host : 'Open in a private Workspace window';
                } else if (tile?.querySelector('[data-web-install]')) {
                    location.reload();
                    return;
                }
                close();
            } catch {
                message.textContent = 'Could not confirm the result. Refresh Workspace before trying again.';
                save.hidden = true;
            } finally {
                for (const control of modes) control.disabled = false;
                cancel.disabled = destination.disabled = false;
                if (launch) launch.disabled = false;
                if (panel.hidden) modes.find(m => m.getAttribute('aria-pressed') === 'true').focus();
            }
        });
    }

    const root = document.querySelector('[data-web-apps]');
    if (!root) return;
    const publish = root.querySelector('[data-web-publish]');
    if (publish) {
        const approval = publish.querySelector('[data-web-approver]');
        if (approval) {
            const policy = publish.elements.namedItem('policy');
            const recipient = publish.elements.namedItem('approver');
            const update = () => {
                approval.hidden = policy.value !== 'TemporaryIpApproval';
                recipient.disabled = approval.hidden;
                recipient.required = !approval.hidden;
            };
            policy.addEventListener('change', update);
            update();
        }
        const name = publish.elements.namedItem('name');
        const mode = publish.elements.namedItem('browser');
        const chromium = publish.querySelector('[data-chromium]').dataset.chromium === 'yes';
        const hint = publish.querySelector('[data-mode-hint]');
        const submit = publish.querySelector('button[type="submit"]');
        if (!chromium) mode.value = 'local';
        function modeChanged() {
            const dedicated = mode.value !== '' && mode.value !== 'local';
            submit.disabled = !chromium && !mode.value;
            hint.textContent = dedicated ? 'Opens at the selected HTTPS hostname. Additional services are excluded.' :
                mode.value === 'local' ? 'Proxies this app through LMS in an isolated tab. No DNS or gateway setup required.' :
                chromium ? 'Runs in a private Docker browser at the original address. Reopen within 5 minutes to resume.' : 'Install Docker to use Compatibility Mode.';
            root.classList.toggle('web-browser-mode', dedicated);
        }
        mode.addEventListener('change', modeChanged);
        modeChanged();
        let suggested = '';
        window.lmsWorkspaceServices = {
            dialog(element, open) {
                if (element.showPopover) element.togglePopover(open);
            },
            select(label, key) {
                if (mode.value && mode.value !== 'local') mode.value = 'local';
                for (const option of mode.querySelectorAll('[data-target]'))
                    option.hidden = option.disabled = option.dataset.target !== key;
                modeChanged();
                if (!name.value || name.value === suggested) {
                    suggested = label.slice(0, 80);
                    name.value = suggested;
                }
                publish.querySelector('[role=status]').textContent = 'The tile will be visible to everyone in this CE Workspace.';
            },
            async allowed() {
                const r = await fetch('/application-workspace/web/discovery', { redirect:'error' });
                return r.ok && r.headers.get('content-type')?.includes('application/json');
            },
            async scan(lan, tailnet, docker) {
                const form = new FormData();
                form.set('__RequestVerificationToken', publish.elements.namedItem('__RequestVerificationToken').value);
                if (lan) form.set('lan', 'true');
                if (tailnet) form.set('tailnet', 'true');
                if (docker) form.set('docker', 'true');
                const r = await fetch('/application-workspace/web/discover', { method:'POST', body:form, redirect:'error' });
                return r.status === 202 || r.status === 409;
            }
        };
    }
    for (const form of root.querySelectorAll('[data-web-publish], [data-web-remove], [data-remove-service]')) form.addEventListener('submit', async e => {
        e.preventDefault();
        const button = form.querySelector('button[type="submit"]');
        const status = form.querySelector('[role=status]');
        if (form === publish && !form.elements.namedItem('source')?.value) {
            status.textContent = 'Choose a service using Find service.';
            return;
        }
        if (button.disabled) return;
        if (form !== publish && !form.dataset.confirm) {
            form.dataset.confirm = 'yes';
            status.textContent = form.hasAttribute('data-remove-service') ?
                'Select Remove service again to revoke access and close this app’s sessions.' :
                'Select Unpublish again to revoke Workspace access.';
            setTimeout(() => { delete form.dataset.confirm; status.textContent = ''; }, 6000);
            return;
        }
        button.disabled = true;
        status.textContent = form === publish ? 'Publishing…' : 'Removing…';
        try {
            const body = new FormData(form);
            if (form === publish && body.get('browser') && body.get('browser') !== 'local') {
                for (const key of [...body.keys()]) if (key.startsWith('also-')) body.delete(key);
            }
            const r = await fetch(form.action, { method:'POST', body, redirect:'error' });
            if (!r.ok) {
                status.textContent = [401,403].includes(r.status) ? 'Access changed. Refresh Web apps to check your connection or sign in.' :
                    [400,409].includes(r.status) ? (await r.text()).slice(0,150) : 'Refresh and try again.';
                return;
            }
            location.replace(form === publish ? '/application-workspace' : '/application-workspace?web');
        } catch { status.textContent = 'Could not confirm the result. Refresh and check your LMS session.'; }
        finally { button.disabled = false; }
    });
})();
