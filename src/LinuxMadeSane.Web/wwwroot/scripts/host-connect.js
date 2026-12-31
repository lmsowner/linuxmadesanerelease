/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

// Copyright (c) 2026 LMS Developer. All rights reserved.
// The connection tab owns the request. Neither the opener nor a Blazor circuit is needed.
(() => {
    const form = document.querySelector("form[data-lms-connect-form]");
    if (!form) return;
    const card = form.closest(".connect-card");
    const retry = card.querySelector("[data-retry]");
    const relay = card.querySelector("[data-relay]");
    const pair = card.querySelector("[data-pair]");
    const actions = card.querySelector("[data-launch-actions]");
    const panel = card.querySelector("[data-pair-panel]");
    const localActions = card.querySelector("[data-local-actions]");
    const accountField = panel.querySelector("[data-account-field]");
    const account = accountField.querySelector("select");
    const save = panel.querySelector("[data-save-pair]");
    const fields = panel.querySelector("[data-login-fields]");
    const profiles = fields.querySelector("[data-profile]");
    const username = fields.querySelector("[data-ssh-user]");
    const method = fields.querySelector("[data-method]");
    const password = fields.querySelector("[data-password]");
    const key = fields.querySelector("[data-key]");
    const passphrase = fields.querySelector("[data-passphrase]");
    const loadAccounts = panel.querySelector("[data-use-login]");
    const changeLogin = panel.querySelector("[data-change-login]");
    const pairRelay = panel.querySelector("[data-pair-relay]");
    let useLogin = false;
    let justPaired = false;
    function primary(button, enabled) {
        button.classList.toggle("glass-button-primary", enabled);
        button.classList.toggle("glass-button-ghost", !enabled);
    }
    function clearLogin() {
        useLogin = false;
        for (const field of [username, password, key, passphrase]) field.value = "";
        profiles.replaceChildren();
        method.value = "password";
    }
    function updateLoginFields() {
        const stored = Boolean(profiles.value);
        fields.querySelector("[data-manual-fields]").hidden = stored;
        const useKey = method.value === "key";
        fields.querySelector("[data-password-field]").hidden = useKey;
        fields.querySelector("[data-key-fields]").hidden = !useKey;
        loadAccounts.disabled = !stored && !(username.value.trim() && (useKey ? key.value.trim() : password.value));
    }
    fields.addEventListener("input", updateLoginFields);
    fields.addEventListener("change", updateLoginFields);
    fields.addEventListener("keydown", event => {
        if (event.key === "Enter" && event.target.tagName === "INPUT" && !loadAccounts.disabled) {
            event.preventDefault();
            loadAccounts.click();
        }
    });
    function loginFields(options, message, failed) {
        if (options) {
            const previous = profiles.value;
            profiles.replaceChildren();
            for (const option of options) profiles.add(new Option(option.name + " (" + option.username + ")", option.id));
            profiles.add(new Option("Enter an SSH login", ""));
            if ([...profiles.options].some(o => o.value === previous) && useLogin) profiles.value = previous;
            fields.querySelector("[data-saved-field]").hidden = !options.length;
        }
        stage(failed ? "Direct pairing needs another login" : "Choose an SSH login",
            message + " Open relay connects for this session without saving a pairing.", "login");
        loadAccounts.querySelector(".ui-button-label").textContent = failed ? "Retry pairing" : "Continue pairing";
        updateLoginFields();
        if (failed) pairRelay.focus();
        else (profiles.options.length > 1 ? profiles : username).focus();
    }
    const signIn = panel.querySelector("[data-signin]");
    const check = panel.querySelector("[data-check]");
    const back = panel.querySelector("[data-back]");
    let lastChoice, pending;
    // The LAN and published addresses have separate cookies. Remember only the
    // preferred sign-in route. Never persist the account, grant or SSH login.
    const signInLink = signIn.querySelector("a");
    const routeKey = "lms.pair.route." + location.pathname;
    const published = signInLink && new URL(signInLink.href);
    const canResume = published?.protocol === "https:" && published.origin !== location.origin &&
        published.pathname === location.pathname && published.searchParams.get("pair") === "1";
    if (canResume) signInLink.addEventListener("click", () => {
        try { localStorage.setItem(routeKey, published.origin); } catch { }
    });
    let resumePairing = new URLSearchParams(location.search).get("pair") === "1";
    const title = document.querySelector("#connect-title");
    const heading = title.textContent;
    const destination = card.querySelector("[data-destination]");
    const domain = card.querySelector("[data-host]");
    const spinner = card.querySelector(".spinner");
    const status = card.querySelector("p");
    const initial = status.textContent;
    let busy = false;
    function showActions(headline, message, host, mode) {
        panel.hidden = true;
        title.textContent = headline;
        domain.textContent = host || "";
        domain.hidden = !host;
        destination.hidden = false;
        pair.hidden = mode !== "pair" && mode !== "review";
        relay.hidden = mode === "error";
        retry.hidden = !pair.hidden;
        pair.querySelector(".ui-button-label").textContent = mode === "review" ? "Review pairing" : "Pair for direct access";
        actions.hidden = false;
        title.focus();
        busy = false;
        status.textContent = message;
        spinner.hidden = true;
    }
    const fail = message => showActions("Connection failed", message, null, "error");
    function choose(choice, host) {
        lastChoice = {choice, host};
        if (choice === "lanIdentity") return showActions("Check the local connection",
            "LMS couldn’t verify the saved host and its browser address. Check the address, SSH login and paired identity on Hosts.", host, "error");
        if (choice === "lanRelay") return showActions("Local LMS page unavailable",
            "Retry the local address or open a temporary Edge Gateway relay through the saved SSH connection. The host still needs a running LMS service.", host, choice);
        if (choice === "webUnavailable") return showActions("LMS web page unavailable",
            "SSH can be online while the LMS web page is unreachable. Check the host’s LMS listening address and port, then retry. No relay was opened.", host, "error");
        if (choice === "webDenied") return showActions("LMS web access denied",
            "The host refused direct web access. Check its LMS access rules, then retry. No relay was opened.", host, "error");
        if (choice === "addressUnknown") return showActions("Host address unavailable",
            "LMS couldn’t resolve this address. Check the saved hostname and DNS, then retry. No relay was opened.", host, "error");
        if (choice === "mixedAddress") return showActions("Check the host address",
            "This name resolves to both private and public addresses. Use the host’s private address for a LAN connection. No relay was opened.", host, "error");
        if (choice === "privateAddress") return showActions("Private network detected",
            "Retry the local address first. If it’s unreachable, you can choose a relay when SSH is configured.", host, "error");
        if (choice === "signin") {
            busy = false;
            domain.textContent = host;
            domain.hidden = false;
            destination.hidden = false;
            stage("Sign in to share your LMS account", "Use your passkey or authenticator on the source LMS. Connect will continue on the destination.", "signin");
            back.hidden = true;
            return;
        }
        if (choice === "trust") return showActions("Check the trusted connection",
            "Sign in again on the source LMS and retry. If this continues, check the registered identity and direct sign-in policy in Connection settings.", host, choice);
        if (choice === "noRelay") return showActions("Relay unavailable",
            "This host has no saved SSH connection. Retry Connect to use the registered LMS address.", host, "error");
        if (justPaired && (choice === "pair" || choice === "review")) {
            justPaired = false;
            return showActions("Account saved, but direct sign-in failed",
                "Retry the connection or open a relay for this session. You don’t need to pair again.", host, "retry");
        }
        if (!resumePairing && choice === "pair" && canResume) {
            try {
                if (localStorage.getItem(routeKey) === published.origin) {
                    const next = new URL(published);
                    next.searchParams.delete("pair");
                    return location.replace(next.href);
                }
            } catch { }
        }
        if (resumePairing && (choice === "pair" || choice === "review")) {
            resumePairing = false;
            domain.textContent = host || "";
            domain.hidden = !host;
            destination.hidden = false;
            busy = false;
            return pairing(false);
        }
        if (choice === "pair") return showActions("Pairing required for direct access",
            "Pair once to use this address. You can also open a temporary relay URL for this session.", host, choice);
        if (choice === "review") return showActions("Check your pairing",
            "The host did not accept the saved pairing. Review the account or use the relay for this session.", host, choice);
        showActions(choice === "timeout" ? "Direct connection timed out" : "Direct access unavailable",
            "LMS verified this address but couldn’t complete direct sign-in. Retry or open the relay for this session.", host, choice);
    }
    function stage(headline, message, step) {
        title.textContent = headline;
        status.textContent = message;
        actions.hidden = true;
        panel.hidden = false;
        spinner.hidden = step !== "working";
        accountField.hidden = save.hidden = step !== "accounts";
        fields.hidden = loadAccounts.hidden = step !== "login";
        changeLogin.hidden = step !== "accounts" && step !== "retry";
        pairRelay.hidden = step === "working";
        primary(pairRelay, !["accounts", "signin", "working"].includes(step));
        signIn.hidden = step !== "signin";
        check.hidden = !["retry","machine"].includes(step);
        back.hidden = false;
        back.disabled = false;
        check.dataset.retryLaunch = String(step === "machine");
        title.focus();
    }
    async function pairing(commit, chooseLogin = false) {
        if (busy || (commit && !account.value)) return;
        busy = true;
        const controller = new AbortController();
        pending = controller;
        const timeout = setTimeout(() => controller.abort(), 50000);
        const body = new FormData(form);
        if (commit) body.set("account", account.value);
        if (chooseLogin) body.set("chooseLogin", "true");
        else if (useLogin) {
            if (profiles.value) body.set("loginId", profiles.value);
            else {
                body.set("sshUser", username.value.trim());
                if (method.value === "password") body.set("sshPassword", password.value);
                else { body.set("sshKey", key.value); body.set("sshPassphrase", passphrase.value); }
            }
        }
        stage(commit ? "Pairing your account" : "Pair for direct access",
            commit ? "Saving your choice and checking the connection…" : "Checking how you can sign in to this host…", "working");
        back.disabled = commit;
        try {
            const response = await fetch(form.dataset.pairUrl, {method:"POST", body, mode:"same-origin",
                credentials:"same-origin", cache:"no-store", redirect:"error", signal:controller.signal});
            if (pending !== controller) return;
            if ([400,401,403].includes(response.status)) return stage("Sign in again",
                "Open Hosts in a new session and choose Connect to continue.", "expired");
            if (!response.ok) throw new Error();
            const data = await response.json();
            if (pending !== controller) return;
            switch (data.step) {
                case "saved":
                    justPaired = true;
                    clearLogin();
                    panel.hidden = true;
                    busy = false;
                    return launch();
                case "signin":
                    return stage("Sign in to pair this host",
                        "Sign in to the LMS you started from. You’ll return here to choose an account on the destination.", "signin");
                case "machine":
                    return stage("Trusted connection needs attention",
                        "This host is already set up for direct access. Ask its administrator to check the approved connection, or go back to use the relay.", "machine");
                case "login":
                case "loginError":
                    return loginFields(data.options, data.message, data.step === "loginError" || data.failed);
                case "accounts":
                    if (!data.accounts.length) return stage("No accounts available",
                        "Ask the host administrator to enable your LMS account, then check again.", "retry");
                    account.replaceChildren(new Option("Choose an account", ""));
                    for (const item of data.accounts) account.add(new Option(item.email, item.id));
                    account.value = data.selected || (data.accounts.length === 1 ? data.accounts[0].id : "");
                    if (!account.value) account.selectedIndex = 0;
                    save.disabled = !account.value;
                    stage("Confirm your account", "Pair and connect saves this account for future direct connections from this LMS.", "accounts");
                    return account.focus();
                default: throw new Error();
            }
        } catch {
            if (pending === controller) stage(commit ? "Couldn’t confirm pairing" : "Couldn’t load accounts",
                "Check that this host is reachable and your personal SSH login can link accounts. You can also go back and open the relay.", "retry");
        } finally {
            clearTimeout(timeout);
            if (pending === controller) { pending = null; busy = false; }
        }
    }
    pair.addEventListener("click", () => pairing(false));
    loadAccounts.addEventListener("click", () => { useLogin = true; pairing(false); });
    changeLogin.addEventListener("click", () => pairing(false, true));
    pairRelay.addEventListener("click", () => { clearLogin(); panel.hidden = true; launch(true); });
    window.addEventListener("pagehide", clearLogin);
    check.addEventListener("click", () => {
        if (check.dataset.retryLaunch === "true") { panel.hidden = true; launch(); }
        else pairing(false);
    });
    account.addEventListener("change", () => { save.disabled = !account.value; });
    save.addEventListener("click", () => pairing(true));
    back.addEventListener("click", () => {
        pending?.abort();
        pending = null;
        busy = false;
        clearLogin();
        account.replaceChildren();
        choose(lastChoice.choice, lastChoice.host);
        pair.focus();
    });
    function localSignIn(reason, target) {
        if (target.protocol !== "https:") return fail("Local sign-in requires HTTPS.");
        busy = false;
        destination.hidden = domain.hidden = false;
        domain.textContent = target.host;
        title.textContent = "Open with local sign-in";
        status.textContent = ({
            account: "Your LMS account doesn’t match the saved SSH login or the destination declined your account link. Check Browser sign-in under Connection settings.",
            version: "The destination didn’t offer local sign-in over SSH. Check that both LMS instances are up to date and direct sign-in is enabled.",
            permission: "The destination couldn’t confirm access. Its enabled LMS account must manage this Linux login and the SSH user needs administrator access to LMS.",
            connection: "The local web page is available, but the SSH sign-in check didn’t finish. Check the saved SSH connection or retry."
        })[reason] || "The destination requires its own sign-in.";
        spinner.hidden = true;
        localActions.querySelector("[data-local-retry]").onclick = () => launch();
        localActions.querySelector("[data-local-open]").onclick = () =>
            location.replace(window.lmsTheme?.withHostAppearance?.(target.href) ?? target.href);
        localActions.hidden = false;
        title.focus();
    }
    async function launch(useRelay = false) {
        if (busy) return;
        busy = true;
        actions.hidden = true;
        if (localActions) localActions.hidden = true;
        destination.hidden = true;
        title.textContent = heading;
        spinner.hidden = false;
        status.textContent = useRelay ? "Opening the secure SSH relay…" : initial;
        const request = new AbortController();
        const timer = setTimeout(() => request.abort(), 80000);
        try {
            const body = new FormData(form);
            if (useRelay) body.set("connection", "relay");
            const response = await fetch(form.action, {
                method: "POST", body, credentials: "same-origin",
                mode: "same-origin", redirect: "error", cache: "no-store", signal: request.signal
            });
            if ([400,401,403].includes(response.status))
                return fail("Reopen Hosts and sign in again before connecting.");
            if (response.status === 504) return fail("The connection timed out. Retry to start a fresh connection.");
            if (!response.ok) return fail("LMS could not verify or open the connection. Check the saved host connection settings.");
            const {url, directHandoff, sshLaunch, choice, host, localSignIn: reason} = await response.json();
            if (choice) return choose(choice, host);
            justPaired = false;
            if (!url) throw new Error();
            const target = new URL(url, location.origin);
            if (!["https:", "http:"].includes(target.protocol)) throw new Error();
            if (reason === "source" && (target.protocol !== "https:" || directHandoff || sshLaunch))
                return fail("Reopen Hosts and retry the connection.");
            if (reason && reason !== "source" && localActions) return localSignIn(reason, target);
            status.textContent = "Opening the remote LMS.";
            if (sshLaunch || directHandoff) window.lmsTerminalWindow.submitBrowserHandoff(target.href, directHandoff, sshLaunch);
            else location.replace(window.lmsTheme?.withHostAppearance?.(target.href) ?? target.href);
            const watchdog = setTimeout(() => fail("The destination has not opened. Retry to request a fresh sign-in."), 30000);
            window.addEventListener("pagehide", () => clearTimeout(watchdog), {once:true});
        } catch {
            fail("The connection was interrupted. Retry to start a fresh connection.");
        } finally {
            clearTimeout(timer);
        }
    }
    relay.addEventListener("click", () => launch(true));
    retry.addEventListener("click", () => launch());
    form.addEventListener("submit", event => { event.preventDefault(); if (panel.hidden) launch(); });
    launch();
})();
