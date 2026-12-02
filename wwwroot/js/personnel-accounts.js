// Owner Personnel Accounts: server-authoritative search/filter GETs and protected actions.
(() => {
    'use strict';
    const form = document.querySelector('[data-personnel-filters]');
    if (form) {
        const search = form.querySelector('[name="search"]');
        const role = form.querySelector('[name="roleFilter"]');
        const initial = new URLSearchParams(new FormData(form));
        let debounce;
        let submitting = false;
        const apply = () => {
            if (submitting) return;
            const current = new URLSearchParams(new FormData(form));
            if (current.toString() === initial.toString()) return;
            submitting = true;
            form.requestSubmit();
        };
        role?.addEventListener('change', () => {
            clearTimeout(debounce);
            apply();
        });
        search?.addEventListener('input', () => {
            clearTimeout(debounce);
            debounce = setTimeout(apply, 400);
        });
        search?.addEventListener('search', () => {
            clearTimeout(debounce);
            apply();
        });
        form.addEventListener('submit', () => {
            clearTimeout(debounce);
            submitting = true;
        });
    }
    document.querySelector('[data-personnel-refresh]')?.addEventListener('click', event => {
        const button = event.currentTarget;
        if (button.dataset.loading === 'true') {
            event.preventDefault();
            return;
        }
        button.dataset.loading = 'true';
        button.setAttribute('aria-busy', 'true');
        button.classList.add('is-loading');
    });
    document.querySelectorAll('[data-personnel-confirm]').forEach(form => {
        form.dataset.personnelAsync = 'true';
        let confirmed = false, pending = false, submitting = false;
        const submitButton = form.querySelector('[type=submit]');
        const submitLabel = submitButton?.textContent;
        const initiallyDisabled = submitButton?.disabled;
        form.addEventListener('submit', async event => {
            if (confirmed) {
                confirmed = false;
                if (submitting) { event.preventDefault(); return; }
                submitting = true;
                const button = form.querySelector('[type=submit]');
                if (button) setTimeout(() => {
                    button.disabled = true;
                    button.setAttribute('aria-busy', 'true');
                    button.textContent = 'Processing...';
                }, 0);
                return;
            }
            event.preventDefault();
            event.stopImmediatePropagation();
            if (pending || submitting) return;
            pending = true;
            const submitter = event.submitter;
            const message = form.dataset.personnelConfirm || 'Proceed with this account action?';
            const ask = (text, options) => window.AriesConfirm ? window.AriesConfirm.ask(text, options) : Promise.resolve(window.confirm(text));
            const destructive = /revoke|deactivate|remove/i.test(message);
            const accepted = await ask(message, { title: 'Confirm personnel change', acceptLabel: 'Continue', destructive });
            const finalAcceptance = accepted && await ask('Apply this personnel access change? Existing sessions may be revoked.',
                { title: 'Confirm personnel change', acceptLabel: 'Apply change', destructive });
            pending = false;
            if (!finalAcceptance || !form.isConnected) return;
            confirmed = true;
            if (submitter && submitter.form === form) form.requestSubmit(submitter); else form.requestSubmit();
        });
        window.addEventListener('pageshow', () => {
            confirmed = false; pending = false; submitting = false;
            if (submitButton) { submitButton.disabled = initiallyDisabled; submitButton.removeAttribute('aria-busy'); submitButton.textContent = submitLabel; }
        });
    });
    document.querySelector('.owner-personnel-invite-form')?.addEventListener('submit', event => {
        const form = event.currentTarget;
        if (!form.reportValidity()) return;
        const submit = form.querySelector('[type=submit]');
        if (submit) {
            submit.disabled = true;
            submit.textContent = 'Sending...';
        }
    });
})();
