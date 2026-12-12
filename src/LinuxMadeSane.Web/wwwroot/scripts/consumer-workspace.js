/* Copyright (c) 2026 LMS Developer. All rights reserved.
 * Applicable licence and release scope: see LICENSE.md for details. */

(() => {
    const handoff = document.getElementById("workspace-handoff");
    if (handoff) { handoff.submit(); return; }
    const status = document.querySelector(".workspace-status");
    const signin = document.getElementById("workspace-signin");
    const enrol = document.getElementById("workspace-enrol");
    async function ceremony(button, operation) {
        button.disabled = true;
        status.textContent = "Waiting for your passkey…";
        try {
            if (!window.PublicKeyCredential) throw new Error("This browser does not support passkeys.");
            const prefix = "/apps/passkey/" + operation;
            if (operation === "enrol") {
                const result = await window.lmsPasskeys.enroll("", null, {options: prefix + "/options", complete: prefix + "/complete"});
                status.textContent = result.message || (result.succeeded ? "Passkey added." : "Passkey setup failed.");
                return;
            }
            const result = await postJson(prefix + "/options", {});
            if (!result.succeeded) throw new Error("Sign-in could not start.");
            const publicKey = result.options;
            publicKey.challenge = base64UrlToBuffer(publicKey.challenge);
            publicKey.allowCredentials = (publicKey.allowCredentials || []).map(c => ({...c, id: base64UrlToBuffer(c.id)}));
            const selected = await navigator.credentials.get({publicKey});
            const complete = await postJson(prefix + "/complete", {stateId: result.stateId, credential: publicKeyCredentialToJson(selected)});
            if (!complete.succeeded) throw new Error("Passkey sign-in failed.");
            location.replace("/apps");
        } catch (error) { status.textContent = error.name === "NotAllowedError" ? "No passkey was selected." : error.message; }
        finally { button.disabled = false; }
    }
    signin?.addEventListener("click", () => ceremony(signin, "login"));
    enrol?.addEventListener("click", () => ceremony(enrol, "enrol"));
    const search = document.getElementById("workspace-search");
    const filter = document.getElementById("workspace-filter");
    const tiles = Array.from(document.querySelectorAll("[data-search]"));
    function update() {
        let visible = 0;
        for (const tile of tiles) {
            tile.hidden = !tile.dataset.search.toLocaleLowerCase().includes(search.value.trim().toLocaleLowerCase()) ||
                (filter.value === "fav" && tile.dataset.fav !== "yes") || (filter.value === "recent" && tile.dataset.opened === "0");
            tile.style.order = filter.value === "recent" ? -Number(tile.dataset.opened) : "";
            if (!tile.hidden) visible++;
        }
        document.getElementById("workspace-empty").hidden = visible > 0 || tiles.length === 0;
    }
    search?.addEventListener("input", update);
    filter?.addEventListener("change", update);
})();
