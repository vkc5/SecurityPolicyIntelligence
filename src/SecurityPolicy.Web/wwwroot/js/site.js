// Progressive enhancement only: every page works without JavaScript (confirmations then rely on
// server-side checks). No inline script is used, so the strict Content-Security-Policy stays intact.
(function () {
    "use strict";

    const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)").matches;

    // Ripple feedback on buttons. Position goes through CSS custom properties (CSSOM is allowed by the CSP).
    document.addEventListener("pointerdown", function (event) {
        const button = event.target.closest(".btn, .quick-link");
        if (!button || reducedMotion || button.getAttribute("aria-disabled") === "true") { return; }
        const rect = button.getBoundingClientRect();
        const ripple = document.createElement("span");
        ripple.className = "ripple";
        ripple.setAttribute("aria-hidden", "true");
        ripple.style.setProperty("--x", (event.clientX - rect.left) + "px");
        ripple.style.setProperty("--y", (event.clientY - rect.top) + "px");
        ripple.style.setProperty("--s", String(Math.ceil(Math.hypot(rect.width, rect.height) / 6)));
        button.appendChild(ripple);
        ripple.addEventListener("animationend", function () { ripple.remove(); }, { once: true });
    });

    // Top bar gains a shadow once the page scrolls
    const topbar = document.querySelector(".topbar");
    if (topbar) {
        const onScroll = function () { topbar.classList.toggle("is-scrolled", window.scrollY > 4); };
        window.addEventListener("scroll", onScroll, { passive: true });
        onScroll();
    }

    // Dashboard numbers count up from zero
    if (!reducedMotion) {
        document.querySelectorAll(".stat-value").forEach(function (el) {
            const text = el.textContent.trim();
            if (!/^\d{1,7}$/.test(text)) { return; }
            const target = parseInt(text, 10);
            if (target === 0) { return; }
            const start = performance.now();
            const duration = 900;
            el.textContent = "0";
            function frame(now) {
                const t = Math.min(1, (now - start) / duration);
                el.textContent = String(Math.round(target * (1 - Math.pow(1 - t, 3))));
                if (t < 1) { window.requestAnimationFrame(frame); }
            }
            window.requestAnimationFrame(frame);
            // Guarantee the real value even if animation frames are paused (background tab, print).
            window.setTimeout(function () { el.textContent = text; }, duration + 150);
        });
    }

    // Dropdown menus
    document.querySelectorAll("[data-dropdown]").forEach(function (button) {
        const menu = document.getElementById(button.getAttribute("aria-controls"));
        if (!menu) { return; }
        function close(focusButton) {
            menu.hidden = true;
            button.setAttribute("aria-expanded", "false");
            if (focusButton) { button.focus(); }
        }
        button.addEventListener("click", function (event) {
            event.stopPropagation();
            const open = menu.hidden;
            menu.hidden = !open;
            button.setAttribute("aria-expanded", String(open));
            if (open) { const item = menu.querySelector("a, button"); if (item) { item.focus(); } }
        });
        document.addEventListener("click", function (event) { if (!menu.contains(event.target)) { close(false); } });
        menu.addEventListener("keydown", function (event) { if (event.key === "Escape") { close(true); } });
    });

    // Show / hide password
    document.querySelectorAll("[data-password-toggle]").forEach(function (button) {
        const input = document.getElementById(button.getAttribute("data-password-toggle"));
        if (!input) { return; }
        button.addEventListener("click", function () {
            const show = input.type === "password";
            input.type = show ? "text" : "password";
            button.setAttribute("aria-pressed", String(show));
            button.setAttribute("aria-label", show ? "Hide password" : "Show password");
            const use = button.querySelector("use");
            if (use) { use.setAttribute("href", "/images/icons.svg#i-" + (show ? "eye-off" : "eye")); }
        });
    });

    // Confirmation dialog for sensitive actions: <form data-confirm="...">
    const dialog = document.getElementById("confirm-dialog");
    let pending = null;
    if (dialog) {
        dialog.querySelector("[data-confirm-cancel]").addEventListener("click", function () { pending = null; dialog.close(); });
        dialog.querySelector("[data-confirm-accept]").addEventListener("click", function () {
            const form = pending;
            pending = null;
            dialog.close();
            if (form) { form.dataset.confirmed = "true"; form.requestSubmit(form._submitter || undefined); }
        });
        dialog.addEventListener("close", function () { pending = null; });
    }

    document.querySelectorAll("form").forEach(function (form) {
        form.addEventListener("submit", function (event) {
            if (form.dataset.confirm && form.dataset.confirmed !== "true" && dialog && typeof dialog.showModal === "function") {
                event.preventDefault();
                pending = form;
                form._submitter = event.submitter || null;
                dialog.querySelector("[data-confirm-title]").textContent = form.dataset.confirmTitle || "Please confirm";
                dialog.querySelector("[data-confirm-message]").textContent = form.dataset.confirm;
                dialog.querySelector("[data-confirm-accept]").textContent = form.dataset.confirmAction || "Confirm";
                dialog.showModal();
                return;
            }
            delete form.dataset.confirmed;
            if (form.hasAttribute("data-loading")) {
                const button = event.submitter || form.querySelector("[type=submit]");
                if (button) {
                    // Defer so the button's own name/value is still submitted.
                    window.setTimeout(function () {
                        button.setAttribute("aria-busy", "true");
                        button.setAttribute("aria-disabled", "true");
                        if (button.dataset.loadingText) { button.lastChild.textContent = " " + button.dataset.loadingText; }
                    }, 0);
                }
            }
        });
    });

    // Filters that apply on change
    document.querySelectorAll("[data-autosubmit]").forEach(function (control) {
        control.addEventListener("change", function () { if (control.form) { control.form.requestSubmit(); } });
    });

    // Dismissible alerts
    document.querySelectorAll("[data-dismiss=alert]").forEach(function (button) {
        button.addEventListener("click", function () {
            const alert = button.closest(".alert");
            if (!alert) { return; }
            if (reducedMotion) { alert.remove(); return; }
            alert.classList.add("is-leaving");
            alert.addEventListener("animationend", function () { alert.remove(); }, { once: true });
        });
    });
})();
