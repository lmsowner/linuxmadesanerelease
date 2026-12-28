// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Only handle events inside this particular split view. Never intercept editor,
// text input, dialog or ordinary file browser keys.
const sessions = new WeakMap();
const keys = new Map(Object.entries({
    ArrowDown:"next", ArrowUp:"prev", Home:"first", End:"last", PageDown:"pgdn", PageUp:"pgup",
    Enter:"open", Backspace:"up", ArrowRight:"switch", ArrowLeft:"switch", Tab:"switch",
    Insert:"tag", " ":"tag", "+":"mark", "-":"unmark", "*":"invert", "/":"filter",
    Delete:"delete"
}));

export function attach(root, receiver) {
    if (!root || sessions.has(root)) return;
    const controller = new AbortController();
    sessions.set(root, controller);
    // Blazor may remove the root before DisposeAsync can call detach.
    const parent = root.parentElement;
    const observer = new MutationObserver(() => { if (root.parentElement !== parent) detach(root); });
    observer.observe(parent, {childList:true});
    controller.signal.addEventListener("abort", () => observer.disconnect(), {once:true});
    // The pane dialogs and the transfer dialog share this parent only in
    // Commander. Leave cursor movement inside text fields to the browser.
    parent.addEventListener("keydown", event => {
        if (event.defaultPrevented || event.isComposing || event.altKey || event.ctrlKey || event.metaKey) return;
        const dialog = event.target.closest(".ui-modal-shell");
        if (dialog && event.key === "Tab") {
            const tabs = dialog.querySelectorAll("button:enabled, input:enabled");
            const edge = event.shiftKey ? tabs[0] : tabs[tabs.length - 1];
            if (event.target === edge) {
                event.preventDefault();
                (event.shiftKey ? tabs[tabs.length - 1] : tabs[0]).focus();
            }
            return;
        }
        if (dialog && (event.key === "ArrowLeft" || event.key === "ArrowRight")) {
            const row = event.target.closest(".ui-modal-footer, .host-file-rename-actions");
            if (!row) return;
            const buttons = Array.from(row.querySelectorAll("button:enabled"));
            const index = buttons.indexOf(event.target);
            if (index < 0) return;
            event.preventDefault();
            buttons[(index + buttons.length + (event.key === "ArrowLeft" ? -1 : 1)) % buttons.length].focus();
            return;
        }
        if (event.key !== "Escape") return;
        const close = dialog ? dialog.querySelector(".ui-modal-header-right button:last-child")
            : event.target.closest(".commander-preview")?.querySelector(".host-file-preview-actions button:last-child");
        if (close) { event.preventDefault(); close.click(); }
    }, {signal:controller.signal});
    // Saving or reverting disables the clicked button. Keep Esc and typing
    // in the editor if the browser drops focus back to the document.
    parent.addEventListener("focusout", event => {
        if (event.relatedTarget || !event.target.matches(".commander-preview .host-file-preview-actions button")) return;
        requestAnimationFrame(() => {
            if (!controller.signal.aborted && document.activeElement === document.body && root.inert)
                focus(root, "overlay");
        });
    }, {signal:controller.signal});
    let escapeTime = 0;
    root.addEventListener("pointerdown", () => { escapeTime = 0; }, {signal:controller.signal});
    root.addEventListener("keydown", event => {
        if (event.defaultPrevented || event.isComposing || event.metaKey || root.inert ||
            event.target.closest('[role=dialog]')) return;
        const key = event.key;
        const list = root.querySelector('.mc-list[data-active=yes]');
        const row = list?.querySelector('.mc-row');
        function send(action) {
            event.preventDefault();
            event.stopPropagation();
            if (event.repeat && !["next","prev","pgdn","pgup","tag","tagUp"].includes(action)) return;
            const count = row ? Math.max(1, Math.floor(list.clientHeight / row.getBoundingClientRect().height)) : 1;
            receiver.invokeMethodAsync("Key", action, count).catch(() => {});
        }
        const prefix = escapeTime && performance.now() - escapeTime < 1200;
        escapeTime = 0;
        if (prefix && /^[0-9]$/.test(key)) return send(key === "0" ? "10" : key);
        if (key === "Escape") {
            if (!prefix && event.target === list && list.dataset.filter === "no" && !root.querySelector('[role=menu]')) {
                event.preventDefault();
                escapeTime = performance.now();
                return;
            }
            return send("escape");
        }
        if (event.target.closest("input,textarea,select,[contenteditable]")) return;
        const menu = root.querySelector('[role=menu]');
        if (menu) {
            const items = Array.from(menu.querySelectorAll('[role=menuitem]'));
            const i = items.indexOf(document.activeElement);
            if (key === "ArrowRight" || key === "ArrowLeft") return send(key === "ArrowRight" ? "nextMenu" : "previousMenu");
            if (key === "Tab" || key === "F9") return send("escape");
            if (["ArrowDown","ArrowUp","Home","End"].includes(key)) {
                event.preventDefault();
                const next = key === "Home" ? 0 : key === "End" ? items.length - 1
                    : (items.length+i+(key === "ArrowDown" ? 1 : -1)) % items.length;
                items[next]?.focus();
            }
            return;
        }
        if (event.shiftKey && key === "F6") return send("rename");
        if (/^F([1-9]|10)$/.test(key) && !event.ctrlKey && !event.altKey && !event.shiftKey)
            return send(key.slice(1));
        if (!event.target.closest(".mc-list")) return;
        if (event.ctrlKey || event.altKey) {
            const chord = (event.ctrlKey ? "ctrl" : "alt")+key.toLowerCase();
            const action = { "ctrl ":"measure", ctrlr:"refresh", ctrlu:"swap", "alt.":"hidden", altc:"cd", alts:"filter" }[chord];
            if (action) send(action);
            return;
        }
        if (event.shiftKey && key === "Tab") return; // Allow keyboard users to leave the panels.
        if (event.shiftKey && key === "ArrowUp") return send("tagUp");
        if (event.shiftKey && key === "ArrowDown") return send("tag");
        if (keys.has(key)) send(keys.get(key));
    }, {signal:controller.signal});
}

export function focus(root, target) {
    if (!root || !root.isConnected) return;
    if (target === "overlay") {
        const panes = root.parentElement.querySelector(".file-manager-panes");
        const next = panes?.querySelector(".ui-modal-shell input:not([disabled]),.ui-modal-footer button,.commander-preview textarea")
            ?? panes?.querySelector(".commander-preview .host-file-preview-actions button:last-child");
        next?.focus({preventScroll:true});
        return;
    }
    const selector = {input:"form input", pane:'.mc-list[data-active=yes]', menu:'[role=menu] [role=menuitem]',
        help:'.mc-help .ui-modal-footer button', review:'.ui-modal-footer button'}[target];
    const element = root.querySelector(selector);
    element?.focus({preventScroll:true});
    if (target==="input") element?.select();
    if (target==="pane") element?.querySelector('[data-current=yes]')?.scrollIntoView({block:"nearest",inline:"nearest"});
}

export function detach(root) {
    sessions.get(root)?.abort();
    sessions.delete(root);
}
