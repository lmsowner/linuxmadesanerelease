/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

(() => {
    const padding = 10;

    const clamp = (value, min, max) => Math.min(Math.max(value, min), max);

    const placeStampDock = root => {
        const trigger = root.querySelector(".edge-http-service-stamp");
        const dock = root.querySelector(".edge-http-service-stamp-dock");
        if (!trigger || !dock) {
            return;
        }

        const panel = root.closest(".ui-modal-panel") || root.closest('[role="dialog"]');
        const bounds = panel
            ? panel.getBoundingClientRect()
            : new DOMRect(padding, padding, window.innerWidth - padding * 2, window.innerHeight - padding * 2);
        const rect = trigger.getBoundingClientRect();
        const width = clamp(
            Math.max(rect.width * 1.55, 15.5 * 16),
            12 * 16,
            Math.min(22 * 16, bounds.width - padding * 2));
        const gap = 10;

        dock.style.position = "fixed";
        dock.style.zIndex = "250";
        dock.style.width = `${Math.round(width)}px`;
        dock.style.maxWidth = `${Math.round(width)}px`;
        dock.style.right = "auto";
        dock.style.bottom = "auto";
        dock.style.visibility = "hidden";
        dock.style.left = `${Math.round(rect.left)}px`;
        dock.style.top = `${Math.round(rect.top)}px`;
        dock.classList.add("is-placed");

        const dockHeight = dock.offsetHeight;
        const spaceAbove = rect.top - bounds.top - padding;
        const spaceBelow = bounds.bottom - rect.bottom - padding;
        const placeAbove = spaceAbove >= dockHeight + gap || spaceAbove >= spaceBelow;

        let top = placeAbove ? rect.top - dockHeight - gap : rect.bottom + gap;
        let left = rect.left + rect.width / 2 - width / 2;

        // A short list may not leave space above or below for the full thumbnail.
        // Prefer the free side of the panel in that case, keeping the trigger visible.
        if (Math.max(spaceAbove, spaceBelow) < dockHeight + gap) {
            if (rect.right + gap + width <= bounds.right - padding) {
                left = rect.right + gap;
            } else if (rect.left - gap - width >= bounds.left + padding) {
                left = rect.left - gap - width;
            }
        }

        const minLeft = bounds.left + padding;
        const maxLeft = bounds.right - padding - width;
        left = maxLeft >= minLeft ? clamp(left, minLeft, maxLeft) : minLeft;

        const minTop = bounds.top + padding;
        const maxTop = bounds.bottom - padding - Math.min(dockHeight, bounds.height - padding * 2);
        top = maxTop >= minTop ? clamp(top, minTop, maxTop) : minTop;

        dock.style.left = `${Math.round(left)}px`;
        dock.style.top = `${Math.round(top)}px`;
        dock.style.transformOrigin = placeAbove ? "center bottom" : "center top";
        dock.classList.toggle("is-above", placeAbove);
        dock.classList.toggle("is-below", !placeAbove);
        dock.style.visibility = "visible";
        dock.setAttribute("aria-hidden", "false");
    };

    const placeHoveredStamps = () => {
        document.querySelectorAll(".edge-http-service-stamp-shell:hover, .edge-http-service-stamp-shell:focus-within")
            .forEach(placeStampDock);
    };

    document.addEventListener("pointerover", event => {
        const stamp = event.target?.closest?.(".edge-http-service-stamp-shell");
        if (stamp) {
            placeStampDock(stamp);
        }
    }, true);

    document.addEventListener("focusin", event => {
        const stamp = event.target?.closest?.(".edge-http-service-stamp-shell");
        if (stamp) {
            placeStampDock(stamp);
        }
    }, true);

    document.addEventListener("load", event => {
        if (event.target.matches?.(".edge-page-preview")) {
            const stamp = event.target.closest(".edge-http-service-stamp-shell");
            if (stamp?.matches(":hover, :focus-within")) placeStampDock(stamp);
        }
    }, true);

    document.addEventListener("scroll", placeHoveredStamps, true);
    window.addEventListener("resize", placeHoveredStamps);
})();
