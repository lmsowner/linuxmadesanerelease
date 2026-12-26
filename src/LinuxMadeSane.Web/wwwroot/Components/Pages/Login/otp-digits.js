/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

class LmsOtpDigits extends HTMLElement {
    constructor() {
        super();
        this.addEventListener("focusin", event => {
            if (event.target.matches(".ui-otp-digit")) event.target.select();
        });
        this.addEventListener("keydown", event => {
            const index = this.digits.indexOf(event.target);
            if (index < 0 || this.pending) return;
            switch (event.key) {
                case "Backspace":
                case "Delete":
                    event.preventDefault();
                    this.erase(index);
                    break;
                case "ArrowLeft":
                case "ArrowRight":
                    event.preventDefault();
                    this.focusDigit(index + (event.key === "ArrowLeft" ? -1 : 1));
                    break;
                case "Enter":
                    event.preventDefault();
                    this.complete();
                    break;
            }
        });
        this.addEventListener("paste", event => {
            const index = this.digits.indexOf(event.target);
            if (index < 0) return;
            const text = event.clipboardData?.getData("text/plain");
            // Some mobile keyboards only supply the paste in beforeinput or input.
            if (!text) return;
            event.preventDefault();
            this.insert(index, text);
        });
        this.addEventListener("beforeinput", event => {
            const index = this.digits.indexOf(event.target);
            if (index < 0 || !event.cancelable) return;
            if (event.inputType === "deleteContentBackward" || event.inputType === "deleteContentForward") {
                event.preventDefault();
                this.erase(index);
            } else if (["insertText", "insertFromPaste", "insertReplacementText"].includes(event.inputType)) {
                const text = event.data || event.dataTransfer?.getData("text/plain");
                if (!text) return;
                event.preventDefault();
                this.insert(index, text);
            }
        });
        // Mobile keyboards and one-time-code autofill can emit only an input event.
        this.addEventListener("input", event => {
            const index = this.digits.indexOf(event.target);
            if (index < 0 || this.pending) return;
            if (event.inputType?.startsWith("delete")) {
                this.focusDigit(index - 1);
                return;
            }
            const text = event.data || event.target.value;
            event.target.value = "";
            this.insert(index, text);
        });
    }

    connectedCallback() {
        // The unenhanced login form accepts one digit per field. Allow the browser
        // to deliver its full autofill value once the enhanced control is present.
        requestAnimationFrame(() => {
            if (!this.isConnected) return;
            for (const input of this.digits) input.maxLength = 6;
            if (this.dataset.focusFirst) this.focusDigit(0);
        });
    }

    get digits() { return Array.from(this.querySelectorAll(".ui-otp-digit")); }

    focusDigit(index) {
        const inputs = this.digits;
        const input = inputs[Math.max(0, Math.min(index, inputs.length - 1))];
        input?.focus();
        input?.select();
    }

    erase(index) {
        if (this.pending) return;
        const inputs = this.digits;
        const toClear = inputs[index].value ? index : Math.max(0, index - 1);
        inputs[toClear].value = "";
        this.focusDigit(index - 1);
    }

    insert(index, text) {
        const value = text.replace(/[\s-]/g, "");
        if (this.pending || !/^[0-9]{1,6}$/.test(value)) return;
        const inputs = this.digits;
        const start = value.length === inputs.length ? 0 : index;
        for (let n = 0; n < value.length && start + n < inputs.length; n++) {
            inputs[start + n].value = value[n];
        }
        this.focusDigit(start + value.length);
        this.complete();
    }

    complete() {
        const inputs = this.digits;
        if (this.pending || inputs.some(input => !/^[0-9]$/.test(input.value))) return;
        const code = inputs.map(input => input.value).join("");
        const completion = this.querySelector("[data-otp-completion]");
        if (completion) {
            // The dialog supplies a new control after a failed attempt.
            this.pending = true;
            for (const input of inputs) input.readOnly = true;
            completion.value = code;
            completion.dispatchEvent(new Event("change", { bubbles: true }));
        } else {
            this.dispatchEvent(new CustomEvent("otp-complete"));
        }
    }
}

if (!customElements.get("lms-otp-digits")) customElements.define("lms-otp-digits", LmsOtpDigits);
