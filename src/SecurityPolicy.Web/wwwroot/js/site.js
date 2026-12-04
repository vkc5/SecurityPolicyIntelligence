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

    // ===== AI Assistant (progressive enhancement: without JavaScript the forms post and the page reloads as usual) =====
    const thread = document.getElementById("chat-thread");
    const composer = document.getElementById("question");
    const wide = window.matchMedia("(min-width: 1024px)");

    // Example questions fill the composer (never submit on their own).
    document.querySelectorAll("[data-example]").forEach(function (button) {
        button.addEventListener("click", function () {
            if (!composer || composer.disabled) { return; }
            composer.value = button.getAttribute("data-example");
            grow();
            composer.focus();
        });
    });

    // The composer grows with its content (up to the CSS max-height).
    function grow() {
        if (!composer) { return; }
        composer.style.height = "auto";
        composer.style.height = composer.scrollHeight + "px";
    }
    if (composer) {
        composer.addEventListener("input", grow);
        grow();
        // Enter sends; Shift+Enter adds a line; Ctrl/Cmd+Enter also sends. IME composition is never interrupted.
        composer.addEventListener("keydown", function (event) {
            if (event.key !== "Enter" || event.isComposing || event.shiftKey) { return; }
            event.preventDefault();
            if (composer.form && composer.value.trim().length > 0 && !composer.readOnly) { composer.form.requestSubmit(); }
        });
    }

    // Open a conversation at its latest exchange: the question and the start of the answer.
    function showLatest() {
        const latest = document.getElementById("latest");
        const target = latest && latest.previousElementSibling && latest.previousElementSibling.classList.contains("msg-user")
            ? latest.previousElementSibling : latest;
        const assistant = document.querySelector(".assistant.has-thread");
        if (!assistant) { return; }
        if (wide.matches && thread) {
            // The page itself stays at the top unless something (an alert) pushed the assistant below the fold.
            const box = assistant.getBoundingClientRect();
            if (box.bottom > window.innerHeight + 1) { assistant.scrollIntoView({ block: "start" }); } else { window.scrollTo(0, 0); }
            if (target) { thread.scrollTop += target.getBoundingClientRect().top - thread.getBoundingClientRect().top - 16; }
        } else if (target) {
            target.scrollIntoView({ block: "start" });
        }
    }
    if (document.querySelector(".assistant.has-thread")) {
        if (!wide.matches) {
            const nav = document.querySelector(".conversation-nav");
            if (nav) { nav.removeAttribute("open"); }
        }
        // The "#latest" fragment is only the no-JavaScript fallback: drop it so the browser does not scroll the page.
        if (window.location.hash === "#latest" && window.history.replaceState) {
            window.history.replaceState(null, "", window.location.pathname + window.location.search);
        }
        // Run after layout (fonts, icons) so offsets are final, and again after load (late fragment scrolling).
        window.requestAnimationFrame(function () { window.requestAnimationFrame(showLatest); });
        window.addEventListener("load", function () { window.setTimeout(showLatest, 0); }, { once: true });
    }

    // While the server prepares an answer: show the question and a progress indicator in the thread.
    function showPending(question) {
        const column = document.querySelector("[data-thread]");
        if (!column) { return; }
        const intro = column.querySelector(".assistant-intro");
        if (intro) { intro.remove(); }
        const user = document.createElement("div");
        user.className = "msg msg-user";
        const bubble = document.createElement("div");
        bubble.className = "msg-bubble";
        bubble.dir = "auto";
        bubble.textContent = question; // text only, never HTML
        user.appendChild(bubble);
        const answer = document.createElement("div");
        answer.className = "msg msg-assistant msg-pending";
        answer.setAttribute("role", "status");
        answer.innerHTML = '<span class="msg-avatar" aria-hidden="true"></span><div class="msg-content"><span class="typing" aria-hidden="true"><span></span><span></span><span></span></span><span>Reading your documents and preparing an answer…</span></div>';
        column.appendChild(user);
        column.appendChild(answer);
        if (wide.matches && thread) { thread.scrollTop = thread.scrollHeight; } else { answer.scrollIntoView({ block: "end" }); }
    }
    document.querySelectorAll("form[data-ask]").forEach(function (form) {
        form.addEventListener("submit", function (event) {
            if (event.defaultPrevented || form.dataset.submitting === "true") { if (form.dataset.submitting === "true") { event.preventDefault(); } return; }
            const field = form.querySelector("[name='Form.Question']");
            const question = field ? field.value.trim() : "";
            if (!question) { return; }
            form.dataset.submitting = "true"; // a second Enter does not send the question twice
            showPending(question);
            if (composer && form.contains(composer)) {
                window.setTimeout(function () { composer.readOnly = true; }, 0); // read-only fields are still submitted
            }
        });
    });
    // Back/forward cache: never leave a stale progress indicator behind.
    window.addEventListener("pageshow", function (event) {
        if (!event.persisted) { return; }
        document.querySelectorAll(".msg-pending").forEach(function (node) { node.remove(); });
        document.querySelectorAll("form[data-ask]").forEach(function (form) { delete form.dataset.submitting; });
        if (composer) { composer.readOnly = false; }
    });

    // Copy an answer's visible text (innerText: never HTML).
    document.querySelectorAll("[data-copy-target]").forEach(function (button) {
        button.addEventListener("click", function () {
            const source = document.getElementById(button.getAttribute("data-copy-target"));
            if (!source || !navigator.clipboard) { return; }
            navigator.clipboard.writeText(source.innerText.trim()).then(function () {
                const label = button.lastChild;
                const original = label.textContent;
                label.textContent = " Copied";
                window.setTimeout(function () { label.textContent = original; }, 1500);
            });
        });
    });
})();
