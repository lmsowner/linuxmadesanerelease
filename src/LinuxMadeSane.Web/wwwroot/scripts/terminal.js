/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

window.lmsTerminal = (() => {
    const terminals = new Map();
    const baseTerminalFontSize = 14;
    let pendingClipboardRead = null;

    function invokeDotNetSafely(dotNetRef, methodName, ...args) {
        if (!dotNetRef) {
            return Promise.resolve();
        }

        try {
            return Promise.resolve(dotNetRef.invokeMethodAsync(methodName, ...args)).catch(() => undefined);
        } catch {
            return Promise.resolve();
        }
    }

    function getState(id) {
        return terminals.get(id);
    }

    function getCssValue(name) {
        return getComputedStyle(document.documentElement).getPropertyValue(name).trim();
    }

    function getCurrentFontScale() {
        const themeSettings = window.lmsTheme?.getThemeSettings?.();
        const settingsScale = Number.parseFloat(themeSettings?.fontScalePercent);
        if (Number.isFinite(settingsScale) && settingsScale > 0) {
            return settingsScale / 100;
        }

        const cssScale = Number.parseFloat(getCssValue("--app-font-scale"));
        return Number.isFinite(cssScale) && cssScale > 0
            ? cssScale
            : 1;
    }

    function getTerminalFontSize() {
        return Math.round(baseTerminalFontSize * getCurrentFontScale() * 100) / 100;
    }

    function buildTerminalTheme(serial = false) {
        if (serial) {
            return { background: "#121820", foreground: "#e5edf6", cursor: "#8ed6ff",
                cursorAccent: "#121820", selectionBackground: "#355474", brightBlack: "#96a4b6" };
        }
        const accentRgb = getCssValue("--color-accent-rgb") || "125, 60, 255";

        return {
            background: getCssValue("--color-base-900") || "#1a0b26",
            foreground: getCssValue("--color-text") || "#f8f5ff",
            cursor: getCssValue("--color-accent") || "#7d3cff",
            selectionBackground: `rgba(${accentRgb}, 0.24)`,
            black: getCssValue("--color-base-950") || "#130817",
            brightBlack: getCssValue("--color-base-800") || "#2d1748",
            red: getCssValue("--color-danger") || "#ff7a94",
            brightRed: getCssValue("--color-danger") || "#ff7a94",
            green: getCssValue("--color-success") || "#7bdcb5",
            brightGreen: getCssValue("--color-success") || "#7bdcb5",
            yellow: getCssValue("--color-warning") || "#ffd36a",
            brightYellow: getCssValue("--color-warning") || "#ffd36a",
            blue: getCssValue("--color-accent-deep") || "#4f21b8",
            brightBlue: getCssValue("--color-accent") || "#7d3cff",
            magenta: getCssValue("--color-accent") || "#7d3cff",
            brightMagenta: getCssValue("--color-accent-bright") || "#d8b6ff",
            cyan: getCssValue("--color-accent-bright") || "#d8b6ff",
            brightCyan: getCssValue("--color-accent-bright") || "#d8b6ff",
            white: getCssValue("--color-text") || "#f8f5ff",
            brightWhite: "#ffffff"
        };
    }

    function applyThemeToTerminal(state) {
        if (!state?.terminal) {
            return;
        }

        state.terminal.options.theme = buildTerminalTheme(state.serial);
        state.terminal.options.fontSize = getTerminalFontSize();
        state.terminal.options.lineHeight = 1.25;
        state.terminal.refresh(0, Math.max(state.terminal.rows - 1, 0));
        scheduleTerminalFit(state);
    }

    function refreshAllThemes() {
        terminals.forEach(state => {
            applyThemeToTerminal(state);
        });
    }

    function scheduleTerminalFit(state) {
        if (!state?.fitAddon || !state?.terminal) {
            return;
        }

        if (state.fitFrame) {
            window.cancelAnimationFrame(state.fitFrame);
        }

        state.fitFrame = window.requestAnimationFrame(() => {
            state.fitFrame = 0;
            try {
                state.fitAddon.fit();
                reportTerminalSize(state);
            } catch {
            }
        });
    }

    function reportTerminalSize(state) {
        if (!state?.terminal) {
            return;
        }

        const columns = state.terminal.cols;
        const rows = state.terminal.rows;
        if (state.lastReportedColumns === columns && state.lastReportedRows === rows) {
            return;
        }

        state.lastReportedColumns = columns;
        state.lastReportedRows = rows;
        void invokeDotNetSafely(state.dotNetRef, "OnTerminalResize", columns, rows);
    }

    function registerQrRenderer(terminal) {
        const rendered = new Set();
        terminal.parser.registerOscHandler(777, data => {
            if (!data.startsWith("lms-qr;")) return false;

            // Only accept a bounded square QR matrix. Never interpret remote output as markup.
            const [, rowsPerLine, modules] = /^lms-qr;([12]);([01]{441,34225})$/.exec(data) ?? [];
            const size = Math.sqrt(modules?.length ?? 0);
            if (!Number.isInteger(size) || size === 0 || terminal.buffer.active.cursorX !== 0) return true;
            const width = rowsPerLine === "2" ? size : size * 2;
            if (width >= terminal.cols) return true;

            const marker = terminal.registerMarker();
            if (!marker) return true;
            const decoration = terminal.registerDecoration({
                marker,
                width,
                height: Math.ceil(size / Number(rowsPerLine)),
                layer: "top"
            });
            if (!decoration) {
                marker.dispose();
                return true;
            }

            const svgNamespace = "http://www.w3.org/2000/svg";
            const image = document.createElementNS(svgNamespace, "svg");
            image.setAttribute("viewBox", `0 0 ${size} ${size}`);
            image.setAttribute("role", "img");
            image.setAttribute("aria-label", "Authenticator QR code");
            image.style.cssText = "display:block;width:100%;height:100%;background:#fff";
            const squares = document.createElementNS(svgNamespace, "path");
            const segments = [];
            for (let index = 0; index < modules.length; index++) {
                if (modules[index] === "1") segments.push(`M${index % size} ${Math.floor(index / size)}h1v1h-1z`);
            }
            squares.setAttribute("d", segments.join(""));
            squares.setAttribute("fill", "#000");
            squares.setAttribute("shape-rendering", "crispEdges");
            image.append(squares);

            rendered.add(marker);
            marker.onDispose(() => rendered.delete(marker));
            if (rendered.size > 8) rendered.values().next().value.dispose();
            decoration.onRender(element => {
                element.style.pointerEvents = "none";
                if (image.parentNode !== element) element.replaceChildren(image);
            });
            return true;
        });
    }

    function enableWebLinks(terminal) {
        const addon = window.WebLinksAddon?.WebLinksAddon;
        if (!addon) return;

        terminal.loadAddon(new addon((event, text) => {
            // Leave dragging and shift-click selection to xterm.
            if (event.button !== 0 || event.shiftKey || terminal.hasSelection()) return;
            let url;
            try {
                url = new URL(text);
            } catch {
                return;
            }
            if (url.protocol === "http:" || url.protocol === "https:") {
                window.open(url.href, "_blank", "noopener,noreferrer");
            }
        }));
    }

    function createTerminal(id, elementId, dotNetRef, serial = false) {
        disposeTerminal(id);

        const element = document.getElementById(elementId);
        if (!element) {
            return false;
        }

        const terminal = new Terminal({
            allowProposedApi: true,
            allowTransparency: true,
            cursorBlink: true,
            cursorStyle: "block",
            fontFamily: '"SFMono-Regular", Consolas, "Liberation Mono", Menlo, monospace',
            fontSize: getTerminalFontSize(),
            lineHeight: 1.25,
            scrollback: serial ? 1000 : 5000,
            theme: buildTerminalTheme(serial)
        });

        const fitAddon = new FitAddon.FitAddon();
        terminal.loadAddon(fitAddon);
        enableWebLinks(terminal);
        terminal.open(element);
        registerQrRenderer(terminal);
        // A delayed or replayed secondary device-attributes reply can end up as
        // literal shell input after tmux finishes probing its client.
        terminal.parser.registerCsiHandler({ prefix: ">", final: "c" },
            () => terminals.get(id)?.usesTmux === true);
        fitAddon.fit();
        terminal.focus();

        const resizeObserver = new ResizeObserver(() => {
            const state = terminals.get(id);
            if (state) {
                scheduleTerminalFit(state);
            }
        });

        resizeObserver.observe(element);

        const dataSubscription = terminal.onData(data => {
            const state = terminals.get(id);
            if (!state || !data) {
                return;
            }

            // xterm owns keyboard and paste semantics. Forward exactly the data it
            // emits to the PTY, including Ctrl+C and bracketed-paste sequences.
            void invokeDotNetSafely(state.dotNetRef, "OnTerminalData", data);
        });

        const selectionSubscription = terminal.onSelectionChange?.(() => {
            const state = terminals.get(id);
            if (!state) {
                return;
            }

            const text = terminal.getSelection() ?? "";
            state.pendingSelectionText = text;
            if (text !== state.lastAutoCopiedSelection) {
                state.lastAutoCopiedSelection = "";
            }
        });

        const documentPointerDownHandler = event => {
            const state = terminals.get(id);
            if (!state?.copyOnSelect || !state.terminal || element.contains(event.target)) {
                return;
            }

            void autoCopySelection(state);
        };

        const terminalPointerUpHandler = () => {
            const state = terminals.get(id);
            if (!state?.copyOnSelect || !state.terminal) {
                return;
            }

            const text = terminal.getSelection() ?? "";
            if (text) {
                state.pendingSelectionText = text;
                void autoCopySelection(state);
            }
        };

        document.addEventListener("pointerdown", documentPointerDownHandler, true);
        element.addEventListener("pointerup", terminalPointerUpHandler);
        element.addEventListener("mouseup", terminalPointerUpHandler);

        terminals.set(id, {
            serial,
            terminal,
            fitAddon,
            resizeObserver,
            dataSubscription,
            selectionSubscription,
            documentPointerDownHandler,
            terminalPointerUpHandler,
            terminalHostElement: element,
            dotNetRef,
            lastOutput: "",
            lastRevision: -1,
            lastReportedColumns: 0,
            lastReportedRows: 0,
            fitFrame: 0,
            copyOnSelect: false,
            pendingSelectionText: "",
            lastAutoCopiedSelection: ""
        });

        reportTerminalSize(terminals.get(id));
        return true;
    }

    function createTransientTerminal(id, elementId, dotNetRef) {
        if (!createTerminal(id, elementId, dotNetRef, true)) return false;
        const state = getState(id);
        // Clear the browser copy even when a disconnected circuit can no longer call dispose.
        state.expiry = window.setTimeout(() => disposeTerminal(id), 10 * 60 * 1000);
        return true;
    }

    function writeTransient(id, chunk) {
        const state = getState(id);
        if (!state?.expiry) return;
        // Back-pressure the stream. Never append guest text to the SSH replay buffer.
        return new Promise(resolve => state.terminal.write(chunk, resolve));
    }

    function writeDelta(id, fullOutput, outputRevision, usesTmux = false) {
        const state = getState(id);
        if (!state) {
            return;
        }

        if (Number.isFinite(outputRevision) && outputRevision < state.lastRevision) return;

        state.usesTmux = usesTmux;
        const output = fullOutput ?? "";
        const previousOutput = state.lastOutput ?? "";

        if (!previousOutput || output.startsWith(previousOutput)) {
            if (output.length > previousOutput.length) {
                state.terminal.write(output.slice(previousOutput.length));
            }
        } else {
            state.terminal.reset();
            state.terminal.write(output);
        }

        state.lastOutput = output;
        if (Number.isFinite(outputRevision)) state.lastRevision = outputRevision;
    }

    function appendChunk(id, chunk, outputRevision, usesTmux = false) {
        const state = getState(id);
        if (!state || !chunk) {
            return;
        }

        if ((state.lastRevision ?? -1) >= outputRevision) {
            return;
        }

        state.usesTmux = usesTmux;
        state.terminal.write(chunk);
        state.lastOutput = (state.lastOutput ?? "") + chunk;
        state.lastRevision = outputRevision;
    }

    function focus(id) {
        const state = getState(id);
        state?.terminal.focus();
    }

    // One-time reveal for the server-upgrade launch. Normal output never scrolls the page.
    function revealUpgradePrompt(id) {
        const state = getState(id);
        if (!state) return;
        window.requestAnimationFrame(() => {
            if (getState(id) !== state) return;
            state.terminal.focus();
            state.terminal.scrollToBottom();
            state.terminalHostElement.scrollIntoView({ behavior: "instant", block: "end", inline: "nearest" });
        });
    }

    function paste(id, text) {
        const state = getState(id);
        if (!state?.terminal || !text) {
            return false;
        }

        state.terminal.paste(text);
        state.terminal.focus();
        return true;
    }

    async function copySelection(id) {
        const state = getState(id);
        const text = state?.terminal.getSelection() ?? "";
        if (text) {
            await writeClipboardText(text);
        }
    }

    function setCopyOnSelect(id, enabled) {
        const state = getState(id);
        if (state) {
            state.copyOnSelect = !!enabled;
        }
    }

    async function autoCopySelection(state) {
        const text = state?.terminal?.getSelection?.() || state?.pendingSelectionText || "";
        if (!text || text === state.lastAutoCopiedSelection) {
            return false;
        }

        const copied = await writeClipboardText(text);
        if (copied) {
            state.lastAutoCopiedSelection = text;
        }

        return copied;
    }

    function getSelection(id) {
        const state = getState(id);
        return state?.terminal.getSelection() ?? "";
    }

    async function writeClipboardText(text) {
        if (navigator.clipboard?.writeText) {
            try {
                await navigator.clipboard.writeText(text);
                return true;
            } catch {
            }
        }

        const fallbackElement = document.createElement("textarea");
        fallbackElement.value = text;
        fallbackElement.setAttribute("readonly", "");
        fallbackElement.style.position = "fixed";
        fallbackElement.style.left = "-9999px";
        fallbackElement.style.top = "0";
        fallbackElement.style.opacity = "0";

        document.body.appendChild(fallbackElement);
        fallbackElement.select();

        try {
            return document.execCommand("copy");
        } catch {
            return false;
        } finally {
            document.body.removeChild(fallbackElement);
        }
    }

    function promptPasteCommand() {
        return new Promise(resolve => {
            const backdrop = document.createElement("div");
            const shell = document.createElement("div");
            const label = document.createElement("div");
            const input = document.createElement("textarea");
            const actions = document.createElement("div");
            const cancel = document.createElement("button");
            const submit = document.createElement("button");
            let completed = false;

            backdrop.style.position = "fixed";
            backdrop.style.inset = "0";
            backdrop.style.zIndex = "2147483647";
            backdrop.style.background = "rgba(0, 0, 0, 0.28)";
            backdrop.style.display = "grid";
            backdrop.style.placeItems = "center";
            backdrop.style.padding = "16px";

            shell.setAttribute("role", "dialog");
            shell.setAttribute("aria-modal", "true");
            shell.setAttribute("aria-label", "Paste command");
            shell.style.width = "min(440px, 100%)";
            shell.style.padding = "16px";
            shell.style.border = `1px solid ${getCssValue("--color-line-strong") || "#9ca3af"}`;
            shell.style.borderRadius = "8px";
            shell.style.background = getCssValue("--surface-elevated") || "#ffffff";
            shell.style.boxShadow = "0 16px 40px rgba(0,0,0,.35)";

            label.textContent = "Type or paste a command. It will appear at the terminal prompt; press Enter there to run it.";
            label.style.marginBottom = "8px";
            label.style.fontSize = "13px";
            label.style.color = getCssValue("--color-text") || "#1f2937";

            input.setAttribute("aria-label", "Command to paste into terminal");
            input.style.boxSizing = "border-box";
            input.style.width = "100%";
            input.style.minHeight = "96px";
            input.style.resize = "vertical";
            input.style.border = `1px solid ${getCssValue("--color-line-strong") || "#9ca3af"}`;
            input.style.borderRadius = "6px";
            input.style.padding = "8px";
            input.style.background = getCssValue("--surface-soft-1") || "#ffffff";
            input.style.color = getCssValue("--color-text") || "#111827";
            input.style.font = "13px monospace";
            input.style.outline = "none";

            actions.style.display = "flex";
            actions.style.justifyContent = "flex-end";
            actions.style.gap = "8px";
            actions.style.marginTop = "12px";

            for (const button of [cancel, submit]) {
                button.type = "button";
                button.style.border = `1px solid ${getCssValue("--color-line-strong") || "#9ca3af"}`;
                button.style.borderRadius = "6px";
                button.style.padding = "7px 12px";
                button.style.cursor = "pointer";
                button.style.color = getCssValue("--color-text") || "#111827";
                button.style.background = getCssValue("--surface-soft-1") || "#ffffff";
            }
            cancel.textContent = "Cancel";
            submit.textContent = "Paste command";

            const finish = value => {
                if (completed) {
                    return;
                }

                completed = true;
                document.removeEventListener("keydown", handleKeydown, true);
                backdrop.remove();
                resolve(value ?? "");
            };

            const handleKeydown = event => {
                if (event.key === "Escape") {
                    event.preventDefault();
                    finish("");
                } else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
                    event.preventDefault();
                    finish(input.value);
                }
            };

            shell.appendChild(label);
            shell.appendChild(input);
            actions.appendChild(cancel);
            actions.appendChild(submit);
            shell.appendChild(actions);
            backdrop.appendChild(shell);
            document.body.appendChild(backdrop);

            cancel.addEventListener("click", () => finish(""));
            submit.addEventListener("click", () => finish(input.value));
            backdrop.addEventListener("pointerdown", event => {
                if (event.target === backdrop) finish("");
            });
            document.addEventListener("keydown", handleKeydown, true);
            input.focus({ preventScroll: true });
        });
    }

    function stageClipboardRead() {
        try {
            pendingClipboardRead = {
                startedAt: Date.now(),
                result: navigator.clipboard?.readText?.().catch(() => null) ?? Promise.resolve(null)
            };
        } catch {
            pendingClipboardRead = { startedAt: Date.now(), result: Promise.resolve(null) };
        }
    }

    async function readClipboard() {
        const staged = pendingClipboardRead;
        pendingClipboardRead = null;
        if (staged && Date.now() - staged.startedAt < 15000) {
            return await staged.result;
        }

        try {
            return await navigator.clipboard?.readText?.() ?? null;
        } catch {
            return null;
        }
    }

    function clear(id) {
        const state = getState(id);
        if (!state) {
            return;
        }

        state.terminal.clear();
        state.lastOutput = "";
        state.lastRevision = -1;
    }

    function resetForNewSession(id, username, target) {
        const state = getState(id);
        if (!state) return;

        state.terminal.reset();
        state.lastOutput = "";
        state.lastRevision = -1;
        const safeUsername = String(username ?? "").replace(/[\x00-\x1f\x7f-\x9f]/g, "").slice(0, 80);
        const safeTarget = String(target ?? "").replace(/[\x00-\x1f\x7f-\x9f]/g, "").slice(0, 160);
        if (safeUsername) state.terminal.write(`[Switching to ${safeUsername} via SSH ${safeTarget}]\r\n`);
    }

    function registerAiPromptShortcut(element, dotNetRef) {
        if (!element || !dotNetRef) {
            return;
        }

        if (element._lmsAiPromptKeydownHandler) {
            element.removeEventListener("keydown", element._lmsAiPromptKeydownHandler);
        }

        const handler = event => {
            if (event.key !== "Enter" || event.shiftKey || event.isComposing) {
                return;
            }

            event.preventDefault();
            void invokeDotNetSafely(dotNetRef, "SubmitPromptFromKeyboardAsync");
        };

        element._lmsAiPromptKeydownHandler = handler;
        element.addEventListener("keydown", handler);
    }

    function disposeTerminal(id) {
        const state = getState(id);
        if (!state) {
            return;
        }

        if (state.expiry) window.clearTimeout(state.expiry);
        state.dataSubscription?.dispose?.();
        state.selectionSubscription?.dispose?.();
        state.resizeObserver?.disconnect?.();
        if (state.documentPointerDownHandler) {
            document.removeEventListener("pointerdown", state.documentPointerDownHandler, true);
        }
        if (state.terminalPointerUpHandler) {
            state.terminalHostElement?.removeEventListener("pointerup", state.terminalPointerUpHandler);
            state.terminalHostElement?.removeEventListener("mouseup", state.terminalPointerUpHandler);
        }
        if (state.fitFrame) {
            window.cancelAnimationFrame(state.fitFrame);
        }
        state.terminal?.dispose?.();
        terminals.delete(id);
    }

    function getContextMenuPosition(hostElement, clientX, clientY) {
        if (!hostElement) {
            return { left: 8, top: 8 };
        }

        const rect = hostElement.getBoundingClientRect();
        const menuWidth = 192;
        const menuHeight = 176;
        const gutter = 8;
        const relativeX = clientX - rect.left;
        const relativeY = clientY - rect.top;
        const maxLeft = Math.max(gutter, rect.width - menuWidth - gutter);
        const maxTop = Math.max(gutter, rect.height - menuHeight - gutter);

        return {
            left: Math.min(Math.max(relativeX, gutter), maxLeft),
            top: Math.min(Math.max(relativeY, gutter), maxTop)
        };
    }

    function scrollElementToBottom(element) {
        if (!element) {
            return false;
        }

        element.scrollTop = element.scrollHeight;
        return true;
    }

    function beginAiPanelResize(container, clientX, minWidth, maxWidth, minConsoleWidth, dotNetRef, tabId) {
        if (!container || !dotNetRef || !tabId || !window.lmsSplitPane) {
            return false;
        }

        return window.lmsSplitPane.beginResize(
            container,
            {
                orientation: "right",
                pointerX: clientX,
                minSize: minWidth,
                maxSize: maxWidth,
                minPrimarySize: minConsoleWidth,
                splitterSize: 10,
                cssVariableName: "--terminal-ai-panel-width",
                callbackMethod: "OnAiPanelWidthChanged",
                contextId: tabId
            },
            dotNetRef);
    }

    window.addEventListener("lms-theme-change", refreshAllThemes);

    return {
        createTerminal,
        writeDelta,
        appendChunk,
        createTransientTerminal,
        writeTransient,
        focus,
        revealUpgradePrompt,
        paste,
        copySelection,
        setCopyOnSelect,
        getSelection,
        stageClipboardRead,
        readClipboard,
        isSecureContext: () => window.isSecureContext,
        promptPasteCommand,
        clear,
        resetForNewSession,
        registerAiPromptShortcut,
        disposeTerminal,
        getContextMenuPosition,
        beginAiPanelResize,
        scrollElementToBottom,
        refreshThemes: refreshAllThemes
    };
})();

window.lmsTerminalWindow = (() => {
    const preparedPopups = new Map();

    function getCenteredPopupPosition(width, height) {
        const hostLeft = typeof window.screenX === "number" ? window.screenX : window.screenLeft;
        const hostTop = typeof window.screenY === "number" ? window.screenY : window.screenTop;
        const hostWidth = window.outerWidth || document.documentElement.clientWidth || screen.availWidth || width;
        const hostHeight = window.outerHeight || document.documentElement.clientHeight || screen.availHeight || height;

        const centeredLeft = Math.round(hostLeft + Math.max((hostWidth - width) / 2, 0));
        const centeredTop = Math.round(hostTop + Math.max((hostHeight - height) / 2, 0));

        return {
            left: Math.max(centeredLeft, 0),
            top: Math.max(centeredTop, 0)
        };
    }

    function openPopupWindow(url, name, width, height) {
        const position = getCenteredPopupPosition(width, height);
        const features = [
            "popup=yes",
            `width=${width}`,
            `height=${height}`,
            `left=${position.left}`,
            `top=${position.top}`,
            "resizable=yes",
            "scrollbars=no"
        ].join(",");

        const popup = window.open(url, name, features);
        if (!popup) {
            return null;
        }

        try {
            popup.focus();
        } catch {
        }

        try {
            popup.resizeTo(width, height);
        } catch {
        }

        try {
            popup.moveTo(position.left, position.top);
        } catch {
        }

        return popup;
    }

    function escapeHtml(value) {
        return String(value || "").replace(/[&<>"']/g, char => ({
            "&": "&amp;",
            "<": "&lt;",
            ">": "&gt;",
            "\"": "&quot;",
            "'": "&#39;"
        }[char]));
    }

    function writePopupStatus(popup, title, message, tone = "info") {
        if (!popup || popup.closed) {
            return false;
        }

        const safeTitle = escapeHtml(title || "Opening Linux Made Sane");
        const safeMessage = escapeHtml(message || "Preparing the connection.");
        const accent = tone === "error" ? "var(--color-danger-text)" : "var(--color-accent)";

        try {
            popup.document.open();
            popup.document.write(`<!doctype html>
<html lang="en">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>${safeTitle}</title>
    <link rel="stylesheet" href="/styles/theme.css">
    <style>
        body {
            align-items: center;
            display: flex;
            justify-content: center;
            margin: 0;
            min-height: 100vh;
        }
        main {
            background: color-mix(in srgb, var(--color-panel) 92%, transparent);
            border: 1px solid var(--color-line);
            border-radius: 14px;
            box-shadow: var(--shadow-card);
            display: grid;
            gap: .75rem;
            max-width: 34rem;
            padding: 1.4rem;
            width: min(calc(100vw - 2rem), 34rem);
        }
        .brand {
            align-items: center;
            display: flex;
            gap: .6rem;
            font-size: .72rem;
            font-weight: 800;
            letter-spacing: .06em;
            text-transform: uppercase;
        }
        .mark {
            align-items: center;
            background: var(--color-accent);
            border-radius: 9px;
            color: var(--color-on-accent);
            display: inline-flex;
            font-weight: 900;
            height: 1.8rem;
            justify-content: center;
            width: 1.8rem;
        }
        h1 {
            font-size: 1.12rem;
            line-height: 1.25;
            margin: .2rem 0 0;
        }
        p {
            color: var(--color-text-muted);
            font-size: .88rem;
            line-height: 1.45;
            margin: 0;
        }
        .spinner {
            animation: spin .9s linear infinite;
            border: 3px solid var(--color-line-strong);
            border-radius: 999px;
            border-top-color: ${accent};
            height: 1.7rem;
            width: 1.7rem;
        }
        .status {
            align-items: center;
            display: flex;
            gap: .75rem;
            margin-top: .25rem;
        }
        @keyframes spin { to { transform: rotate(360deg); } }
    </style>
</head>
<body>
    <main>
        <div class="brand"><span class="mark">L</span><span>Linux Made Sane</span></div>
        <h1>${safeTitle}</h1>
        <div class="status">
            ${tone === "error" ? "" : '<div class="spinner" aria-hidden="true"></div>'}
            <p>${safeMessage}</p>
        </div>
    </main>
</body>
</html>`);
            // about:blank belongs to the invoking document, including a Portal-managed frame.
            const target = popup.document.documentElement;
            const source = document.documentElement;
            for (const property of source.style) {
                if (property.startsWith("--") || property === "color-scheme")
                    target.style.setProperty(property, source.style.getPropertyValue(property));
            }
            target.dataset.themePalette = source.dataset.themePalette || "smooth-grey";
            target.dataset.themeStyle = source.dataset.themeStyle || "default";
            target.dataset.themeScheme = source.dataset.themeScheme || "dark";
            popup.document.close();
            return true;
        } catch {
            return false;
        }
    }

    function preparePopup(name, width = 1180, height = 860) {
        if (!name) {
            return false;
        }

        const popup = openPopupWindow("about:blank", name, width, height);
        if (!popup) {
            return false;
        }

        writePopupStatus(popup, "Opening Linux Made Sane", "Preparing the window.");
        preparedPopups.set(name, popup);
        return true;
    }

    function openBrowserWindow(url) {
        // LMS web connections need normal browser chrome, unlike terminal/desktop popouts.
        const opened = window.open(url, "_blank", "popup=no,toolbar=yes,location=yes,menubar=yes,status=yes,scrollbars=yes,resizable=yes,width=1280,height=900");
        if (!opened) return false;
        opened.opener = null;
        return true;
    }

    // Capture the completed click (including keyboard activation) before Blazor's
    // delegated handler. Opening on pointerdown can steal focus before click fires.
    document.addEventListener("click", event => {
        const control = event.target.closest?.("[data-lms-prepare-popup]");
        if (control && !control.disabled) preparePopup(control.dataset.lmsPreparePopup);
    }, true);

    // Open synchronously on submit (mouse or keyboard). Keep the native POST
    // and its one-use redirect inside the tool window. A blocked popup leaves
    // the original target=_blank submission available to the browser.
    document.addEventListener("submit", event => {
        const form = event.target;
        if (event.defaultPrevented || !form.matches?.("form[data-lms-desktop-popup]") ||
            form.method !== "post" || new URL(form.action).origin !== location.origin) return;
        const popup = openPopupWindow("about:blank", "_blank", 1180, 860);
        if (!popup) return;
        try {
            popup.opener = null;
            const post = popup.document.importNode(form, true);
            post.action = form.action;
            post.target = "_self";
            post.hidden = true;
            popup.document.body.appendChild(post);
            post.submit();
            event.preventDefault();
        } catch {
            popup.close();
        }
    }, true);

    function closePreparedPopup(name) {
        const popup = preparedPopups.get(name);
        preparedPopups.delete(name);
        if (popup && !popup.closed) popup.close();
    }

    function setPreparedPopupStatus(name, title, message, tone = "info") {
        const popup = preparedPopups.get(name);
        return writePopupStatus(popup, title, message, tone);
    }

    function submitBrowserHandoff(url, handoff, sshLaunch) {
        const destination = new URL(url);
        if (destination.protocol !== "https:") throw new Error("HTTPS required for LMS sign-in.");
        const form = document.createElement("form");
        form.method = "post";
        const action = new URL("/LMSMFAAuth/connect/signin", destination.origin).href;
        form.action = window.lmsTheme?.withHostAppearance?.(action) ?? action;
        for (const key of sshLaunch ? ["sshLaunch"] : ["payload", "publicKey", "signature"]) {
            const input = document.createElement("input");
            input.type = "hidden";
            input.name = key;
            input.value = sshLaunch || handoff[key];
            form.appendChild(input);
        }
        document.body.appendChild(form);
        form.submit();
    }

    function openPopup(url, name, width = 1180, height = 860) {
        const preparedPopup = preparedPopups.get(name);
        if (preparedPopup && !preparedPopup.closed) {
            preparedPopups.delete(name);
            try {
                preparedPopup.location.href = url;
                preparedPopup.focus();
                preparedPopup.resizeTo(width, height);
                return true;
            } catch {
            }
        }

        preparedPopups.delete(name);
        return !!openPopupWindow(url, name, width, height);
    }

    function openPopupAfterDelay(
        url,
        name,
        width = 1180,
        height = 860,
        delayMs = 3000,
        refreshUrl = "",
        refreshDelayMs = 3000) {
        const preparedPopup = preparedPopups.get(name);
        const normalizedDelay = Math.max(0, Number(delayMs) || 0);
        const normalizedRefreshDelay = Math.max(0, Number(refreshDelayMs) || 0);
        if (preparedPopup && !preparedPopup.closed) {
            preparedPopups.delete(name);
            window.setTimeout(() => {
                if (preparedPopup.closed) {
                    return;
                }

                try {
                    preparedPopup.location.href = url;
                    preparedPopup.focus();
                    preparedPopup.resizeTo(width, height);
                } catch {
                    try {
                        preparedPopup.location.replace(url);
                    } catch {
                    }
                }

                if (refreshUrl) {
                    window.setTimeout(() => {
                        if (preparedPopup.closed) {
                            return;
                        }

                        try {
                            preparedPopup.location.href = refreshUrl;
                        } catch {
                            try {
                                preparedPopup.location.replace(refreshUrl);
                            } catch {
                            }
                        }
                    }, normalizedRefreshDelay);
                }
            }, normalizedDelay);
            return true;
        }

        preparedPopups.delete(name);
        return !!openPopupWindow(url, name, width, height);
    }

    function handleReattachToMain(url) {
        if (window.opener && !window.opener.closed) {
            try {
                window.opener.location.href = url;
                window.opener.focus();
                window.close();
                return true;
            } catch {
            }
        }

        window.location.href = url;
        return false;
    }

    function getCloseWhenSessionEnds() {
        try { return window.localStorage.getItem("lms-terminal-close-when-session-ends") === "true"; }
        catch { return false; }
    }

    function setCloseWhenSessionEnds(enabled) {
        try { window.localStorage.setItem("lms-terminal-close-when-session-ends", String(enabled)); }
        catch { }
    }

    function closeSelf() {
        window.close();
    }

    return {
        openPopupWindow,
        preparePopup,
        submitBrowserHandoff,
        openBrowserWindow,
        closePreparedPopup,
        setPreparedPopupStatus,
        openPopup,
        openPopupAfterDelay,
        handleReattachToMain,
        closeSelf,
        getCloseWhenSessionEnds,
        setCloseWhenSessionEnds
    };
})();
