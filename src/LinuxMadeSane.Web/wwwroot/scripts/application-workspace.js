/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

(() => {
    const find = selector => document.querySelector(selector);
    const manage = !!find('.native-content[data-view="manage"]');
    const pair = find("#pair");
    const status = find("#status");
    let previous, expiry;
    let busy = false;
    const recoveries = new Map();
    for (const panel of document.querySelectorAll('[data-recovery]')) {
        const link = panel.querySelector('[data-reconnect]');
        const resume = panel.querySelector('[data-resume]');
        resume?.addEventListener('submit', () => {
            pending = Date.now()+30000;
            hint.textContent = 'Resuming Windows…';
        });
        const hint = panel.querySelector('[data-session-hint]');
        const state = panel.querySelector('[data-session-state]');
        let needsCatalogue = state.textContent !== 'Ready';
        let pending = 0;
        link?.addEventListener('click', () => {
            pending = Date.now()+30000;
            hint.textContent = 'Opening Remote Desktop… Keep it open and return here once connected.';
        });
        recoveries.set(panel.dataset.recovery, current => {
            const ready = current === 'Ready';
            panel.hidden = ready;
            const standby = (!!resume || panel.dataset.appResume === 'yes') && current === 'Disconnected';
            if (resume) resume.hidden = !standby;
            if (link) link.hidden = standby;
            const label = standby ? 'Ready to resume' : current;
            if (state.textContent !== label) {
                state.textContent = label;
                pending = 0;
            }
            if (ready) {
                const restore = needsCatalogue;
                needsCatalogue = false;
                return restore;
            }
            needsCatalogue = true;
            if (Date.now() < pending) return false;
            const message = hint.dataset[current.toLowerCase()] || hint.dataset.unavailable;
            if (hint.textContent !== message) hint.textContent = message;
            return false;
        });
    }
    async function poll() {
        if (busy || document.hidden) return;
        busy = true;
        try {
            const res = await fetch("/application-workspace/status",{redirect:"error"});
            if (!res.ok) throw Error();
            const data = await res.json();
            if (manage && data.pending.some(p=>!find('#pending input[value="'+p.id+'"]'))) {
                location.replace("/application-workspace?manage");return;
            }
            if (!manage) {
                const visible = Array.from(document.querySelectorAll('[data-shared]'), tile => tile.dataset.host + '/' + tile.dataset.shared);
                const allowed = data.hosts.filter(h=>h.shared).flatMap(h=>h.items.map(i=>h.id+'/'+i.id));
                if (visible.sort().join() !== allowed.sort().join()) { location.reload(); return; }
            }
            let restored = false;
            for (const host of data.hosts) {
                if (manage && host.shared) {
                    const row = find('[data-host="'+host.id+'"][data-published]');
                    if (!row || Number(row.dataset.published)!==host.items.length) find('#refresh').hidden=false;
                }
                if (recoveries.get(host.id)?.(host.state)) restored = true;
                for (const row of document.querySelectorAll('[data-host="'+host.id+'"]')) {
                    const panel = find('[data-recovery="'+host.id+'"]');
                    const standby = host.state==='Disconnected' && (panel?.dataset.appResume === 'yes' || !!panel?.querySelector('[data-resume]'));
                    row.querySelector('[data-state]').textContent=standby?'Ready to resume':host.state;
                    row.querySelector('[data-error]').textContent=host.error||'';
                    const build=row.querySelector('[data-client-build]');
                    if (build) {
                        build.hidden=!host.clientBuild;
                        build.textContent='Client '+host.clientBuild+(host.pendingBuild ?
                            ' · Update '+host.pendingBuild+' ready. Installs when viewers close.' : '');
                    }
                    const action=row.querySelector('button[value="open"]');
                    if (action) {
                        const item=host.items.find(x=>x.id===row.querySelector('[name=item]').value);
                        action.disabled=!standby && (host.state!=='Ready'||!item||item.available===false);
                        const close=row.querySelector('[data-force-close]');
                        if(close){
                            close.hidden=standby||action.disabled||!item?.running||!item.closeKey;
                            close.elements.instance.value=close.hidden?'':item.closeKey;
                        }
                        const elevation=row.querySelector('[data-elevation]');
                        if (elevation) {
                            elevation.hidden=standby || action.disabled || !item?.canElevate || !!item.running;
                            if (elevation.hidden) elevation.querySelector('input').checked=false;
                        }
                        action.querySelector('.ui-button-label').textContent=standby?'Open':item?.running?'Reconnect':'Launch';
                    }
                }
            }
            window.lmsAppWindows?.update(data.windows);
            // A page loaded without a session has only the saved tiles. Restore
            // icons and discovery once, without losing an in-progress form or filter.
            if (restored) {
                if (!manage && !find('#workspace-search')?.value && find('#workspace-filter')?.value === 'all' &&
                    find('#codec')?.value === 'stock' && !find('.workspace-controls details[open]')) {
                    location.reload();
                    return;
                }
                find('#refresh').hidden = false;
            }
            const signature=JSON.stringify(data.hosts);
            if (previous && signature!==previous) find('#refresh').hidden=false;
            if (manage && data.hosts.some(h=>!h.shared && h.items.length!==document.querySelectorAll('[data-host="'+h.id+'"] .native-row').length))find('#refresh').hidden=false;
            previous=signature;
        } catch { status.textContent="Connection interrupted. Refresh to check your LMS session.";find('#refresh').hidden=false; }
        finally {busy=false}
    }
    pair?.addEventListener("submit",async e=>{
        e.preventDefault();
        const state=find('#pair-state');
        state.textContent="Creating pairing code…";
        find('#invitation').hidden=true;
        try {
            const response=await fetch(pair.action,{method:"POST",body:new FormData(pair),redirect:"error"});
            if(!response.ok) throw Error();
            const result=await response.json();
            find('#peer').textContent='LMS instance '+result.instance+(result.certificate?' · TLS SHA256 '+result.certificate:'');
            find('#code').value=result.code;
            clearTimeout(expiry);
            find('#invitation').hidden=false;
            state.textContent="Waiting for the agent. Compare the fingerprint before approval.";
            expiry=setTimeout(()=>{find('#code').value='';find('#invitation').hidden=true},300000);
        } catch {state.textContent="Unable to create a code. Refresh or wait for existing codes to expire."}
    });
    find('#copy')?.addEventListener("click",async()=>{
        try {await navigator.clipboard.writeText(find('#code').value);find('#pair-state').textContent="Copied. Only paste into the intended Windows agent."}
        catch {find('#code').select()}
    });
    document.querySelectorAll('[data-discovery]').forEach(box=>box.oninput=()=>{
        const parent=box.closest('details');
        for(const row of parent.querySelectorAll('.native-row'))row.hidden=!row.textContent.toLowerCase().includes(box.value.trim().toLowerCase());
        parent.querySelector('[data-no-results]').hidden=!!parent.querySelector('.native-row:not([hidden])');
    });
    for (const form of document.querySelectorAll(".native-content form")) form.addEventListener('submit',e=>{
        if(form.hasAttribute('data-force-close')){
            e.preventDefault();
            const row=form.closest('article');
            const body=new FormData(form);
            body.set('op','force-close');
            if(form.hidden||!body.get('instance')||!confirm('Force close '+row.querySelector('h2').textContent+'? Unsaved work will be lost. You can launch it again afterwards.'))return;
            const button=form.querySelector('button');
            button.disabled=true;
            fetch(form.action,{method:'POST',body}).then(async response=>{
                if(!response.ok)throw Error();
                await poll();
            }).catch(()=>alert('Could not confirm the application closed. Check its status and try again.'))
              .finally(()=>{button.disabled=false;});
            return;
        }
        if(form.hasAttribute('data-revoke')&&!confirm('Revoke this host and disconnect all its windows?')){e.preventDefault();return}
        if(form.elements.codec) {
            form.elements.codec.value=find('#codec').value;
            window.lmsAppWindows?.launch(e, form);
            const admin=form.elements.namedItem('asAdmin');
            if (admin?.checked) setTimeout(()=>{admin.checked=false;},0);
        }
    });
    document.addEventListener('visibilitychange', () => {
        if (status.isConnected && !document.hidden) poll();
    });
    poll();const timer=setInterval(()=>{if(!status.isConnected){clearInterval(timer);clearTimeout(expiry);return}poll()},2500);
})();
