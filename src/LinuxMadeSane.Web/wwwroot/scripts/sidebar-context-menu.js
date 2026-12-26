// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
const bindings = new WeakMap();
export function bind(shell, menu, callback) {
    const sidebar = shell.closest('aside') || shell;
    if (bindings.has(shell)) return;
    const close = () => { if (menu.matches(':popover-open')) menu.hidePopover(); };
    // Context-dependent tabs (for example a selected container's settings) are
    // taken from the rendered controls, preserving their disabled/access state.
    const addSelectionTabs = () => {
        menu.querySelectorAll('[data-selection-tabs]').forEach(node => node.remove());
        const destinations = [...menu.querySelectorAll('[data-navigation-destination]')];
        const knownKeys = new Set([...menu.querySelectorAll('a[href]')].flatMap(a =>
            [...new URL(a.href).searchParams.keys()].filter(key => key.startsWith('nav-'))));
        for (const control of document.querySelectorAll('.content-shell [data-navigation-tabs]')) {
            const key = control.dataset.navigationTabs;
            if (!key || knownKeys.has('nav-' + key)) continue;
            const parent = control.parentElement.closest('[data-navigation-tabs]');
            if (!parent) continue;
            const active = parent.querySelector(':scope > .tab-control-bar [role=tab][aria-selected=true]');
            const destination = destinations.find(node => new URL(node.dataset.navigationDestination, location.origin).pathname === location.pathname);
            const panel = destination?.querySelector('.host-file-context-submenu-panel');
            if (!panel) continue;
            const submenu = document.createElement('div');
            submenu.className = 'host-file-context-submenu';
            submenu.dataset.selectionTabs = key;
            const trigger = document.createElement('button');
            trigger.type = 'button'; trigger.className = 'ui-context-menu-button host-file-context-submenu-trigger';
            trigger.setAttribute('role', 'menuitem'); trigger.setAttribute('aria-haspopup', 'menu'); trigger.setAttribute('aria-expanded', 'false');
            trigger.textContent = (active?.textContent.trim() || 'Current selection') + ' — selection';
            const children = document.createElement('div');
            children.className = 'host-file-context-submenu-panel'; children.setAttribute('role', 'menu');
            for (const tab of control.querySelectorAll(':scope > .tab-control-bar [role=tab]')) {
                const button = document.createElement('button');
                button.type = 'button'; button.className = 'ui-context-menu-button'; button.setAttribute('role', 'menuitem');
                button.textContent = tab.textContent.trim(); button.disabled = tab.disabled;
                button.addEventListener('click', () => { tab.click(); tab.focus(); });
                children.append(button);
            }
            submenu.append(trigger, children); panel.append(submenu);
        }
    };
    const open = event => {
        event.preventDefault();
        addSelectionTabs();
        for (const submenu of menu.querySelectorAll('.submenu-open')) { submenu.classList.remove('submenu-open'); submenu.querySelector('button')?.setAttribute('aria-expanded', 'false'); }
        menu.dataset.contextX = event.clientX;
        menu.dataset.contextY = event.clientY;
        if (!menu.matches(':popover-open')) menu.showPopover();
        // Reuse the File Manager's viewport-aware menu and flyout positioning.
        window.lmsFileBrowser.positionContextMenus();
        menu.focus();
    };
    const contextMenu = event => {
        if (event.defaultPrevented || !(event.target instanceof Element)) return;
        const inSidebar = sidebar.contains(event.target);
        if (!inSidebar && event.target.closest('input,textarea,select,[contenteditable="true"]')) return;
        const header = event.target.closest('h1,h2,h3,h4,h5,h6,header,.hero-panel,.page-header-toolbar,.table-header');
        if (inSidebar || header) open(event);
    };
    const click = event => {
        if (event.target.closest('.host-file-context-submenu-trigger')) return;
        if (event.target.closest('button, a')) close();
    };
    const key = event => {
        if (event.key === 'Escape') { close(); shell.querySelector('a,button')?.focus(); return; }
        const submenu = event.target.closest('.host-file-context-submenu');
        if (event.key === 'ArrowRight' && submenu) {
            event.preventDefault();
            submenu.querySelector('.host-file-context-submenu-panel')?.querySelector('button:not(:disabled),a[href]')?.focus();
            return;
        }
        const scope = event.target.closest('.host-file-context-submenu-panel') || menu;
        if (event.key === 'ArrowLeft' && scope !== menu) {
            event.preventDefault();
            const parent = scope.parentElement;
            parent.querySelector('.host-file-context-submenu-trigger')?.focus();
            parent.classList.remove('submenu-open');
            parent.querySelector('button')?.setAttribute('aria-expanded', 'false');
            return;
        }
        const choices = [...scope.querySelectorAll('button:not(:disabled),a[href]')].filter(item => item.getClientRects().length &&
            (item.closest('.host-file-context-submenu-panel') || menu) === scope);
        if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key) || !choices.length) return;
        event.preventDefault();
        const index = choices.indexOf(document.activeElement);
        const next = event.key === 'Home' ? 0 : event.key === 'End' ? choices.length - 1 :
            (index + (event.key === 'ArrowDown' ? 1 : -1) + choices.length) % choices.length;
        choices[next].focus();
    };
    const pruneSiblingMenus = event => {
        const active = event.target.closest('.host-file-context-submenu');
        if (!active) return;
        for (const other of menu.querySelectorAll('.submenu-open')) {
            if (other !== active && !other.contains(active)) {
                other.classList.remove('submenu-open');
                other.querySelector('.host-file-context-submenu-trigger')?.setAttribute('aria-expanded', 'false');
            }
        }
    };
    menu.addEventListener('focusin', pruneSiblingMenus);
    menu.addEventListener('pointerover', pruneSiblingMenus);
    const dismissOutside = event => { if (!menu.contains(event.target)) close(); };
    const dismissNavigation = event => {
        if (!shell.classList.contains('mobile-open')) return;
        const escape = event.type === 'keydown' && event.key === 'Escape';
        if (event.type === 'keydown' && !escape) return;
        if (!escape && shell.contains(event.target)) return;
        callback?.invokeMethodAsync('DismissMobileMenuAsync').catch(() => {});
        if (escape) shell.querySelector('.sidebar-mobile-menu-button')?.focus();
    };
    document.addEventListener('pointerdown', dismissNavigation, true);
    document.addEventListener('focusin', dismissNavigation, true);
    document.addEventListener('keydown', dismissNavigation, true);
    document.addEventListener('contextmenu', contextMenu);
    document.addEventListener('pointerdown', dismissOutside, true);
    document.addEventListener('focusin', dismissOutside, true);
    menu.addEventListener('click', click);
    menu.addEventListener('keydown', key);
    // Manual dismissal avoids native light-dismiss on the right-button release
    // that follows opening a context menu. Keep the top layer to prevent clipping.
    shell.dataset.sidebarReady = "true";
    bindings.set(shell, () => {
        delete shell.dataset.sidebarReady;
        document.removeEventListener('pointerdown', dismissNavigation, true);
        document.removeEventListener('focusin', dismissNavigation, true);
        document.removeEventListener('keydown', dismissNavigation, true);
        close(); document.removeEventListener('contextmenu', contextMenu);
        menu.removeEventListener('focusin', pruneSiblingMenus);
        menu.removeEventListener('pointerover', pruneSiblingMenus);
        menu.removeEventListener('click', click); menu.removeEventListener('keydown', key);
        document.removeEventListener('pointerdown', dismissOutside, true);
        document.removeEventListener('focusin', dismissOutside, true);
    });
}
export function unbind(shell) { bindings.get(shell)?.(); bindings.delete(shell); }
