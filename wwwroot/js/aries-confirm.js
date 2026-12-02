/* Accessible, reusable confirmation without changing the submitting form. */
(() => {
  'use strict';
  let active = false;
  const queue = [];
  function next() {
    if (active || !queue.length) return;
    active = true;
    const { message, options, resolve } = queue.shift();
    const dialog = document.createElement('dialog');
    if (typeof dialog.showModal !== 'function') {
      active = false;
      resolve(window.confirm(message));
      next();
      return;
    }
    dialog.className = 'aries-confirm-dialog' + (options.destructive ? ' is-destructive' : '');
    dialog.setAttribute('aria-labelledby', 'ariesConfirmTitle');
    dialog.setAttribute('aria-describedby', 'ariesConfirmMessage');
    const header = document.createElement('header');
    header.className = 'aries-confirm-header';
    const title = document.createElement('h2');
    title.id = 'ariesConfirmTitle';
    title.textContent = options.title || 'Please confirm';
    header.append(title);
    const body = document.createElement('div');
    body.className = 'aries-confirm-body';
    const description = document.createElement('p');
    description.id = 'ariesConfirmMessage';
    description.style.whiteSpace = 'pre-line';
    description.textContent = message;
    body.append(description);
    const actions = document.createElement('footer');
    actions.className = 'aries-confirm-actions';
    const cancel = document.createElement('button');
    cancel.type = 'button';
    cancel.className = 'aries-confirm-cancel';
    cancel.textContent = options.cancelLabel || 'Cancel';
    const accept = document.createElement('button');
    accept.type = 'button';
    accept.className = 'aries-confirm-accept';
    accept.textContent = options.acceptLabel || 'Continue';
    actions.append(cancel, accept);
    dialog.append(header, body, actions);
    const previous = document.activeElement;
    const oldOverflow = document.body.style.overflow;
    let result = false;
    dialog.addEventListener('keydown', event => {
      if (event.key !== 'Tab') return;
      const controls = [cancel, accept].filter(control => !control.disabled);
      if (!controls.length) { event.preventDefault(); return; }
      const current = document.activeElement;
      if (event.shiftKey && (current === controls[0] || !dialog.contains(current))) {
        event.preventDefault(); controls[controls.length - 1].focus();
      } else if (!event.shiftKey && (current === controls[controls.length - 1] || !dialog.contains(current))) {
        event.preventDefault(); controls[0].focus();
      }
    });
    cancel.addEventListener('click', () => dialog.close());
    accept.addEventListener('click', () => { result = true; dialog.close(); });
    dialog.addEventListener('close', () => {
      document.body.style.overflow = oldOverflow;
      dialog.remove();
      if (previous instanceof HTMLElement && previous.isConnected) previous.focus();
      active = false;
      resolve(result);
      next();
    }, { once: true });
    document.body.append(dialog);
    try {
      dialog.showModal();
      document.body.style.overflow = 'hidden';
      cancel.focus();
    } catch {
      dialog.remove();
      active = false;
      resolve(window.confirm(message));
      next();
    }
  }
  window.AriesConfirm = {
    ask(message, options = {}) {
      return new Promise(resolve => { queue.push({ message: String(message), options, resolve }); next(); });
    }
  };
})();

// Use the existing Bootstrap modal and keep keyboard focus on a visible account control.
(() => {
    const modal = document.getElementById('logoutConfirmModal');
    if (!modal) return;
    let trigger;
    modal.addEventListener('show.bs.modal', event => { trigger = event.relatedTarget; });
    modal.addEventListener('shown.bs.modal', () => modal.querySelector('[data-bs-dismiss]').focus());
    modal.addEventListener('hidden.bs.modal', () => {
        if (!trigger) return;
        if (!trigger.getClientRects().length) {
            const toggle = trigger.closest('.dropdown')?.querySelector('[data-bs-toggle="dropdown"]');
            if (toggle && window.bootstrap?.Dropdown) window.bootstrap.Dropdown.getOrCreateInstance(toggle).show();
            if (!trigger.getClientRects().length) {
                toggle?.focus();
                return;
            }
        }
        trigger.focus();
    });
    const form = modal.querySelector('form');
    const submit = form.querySelector('button[type="submit"]');
    let submitting = false;
    form.addEventListener('submit', event => {
        if (submitting) {
            event.preventDefault();
            return;
        }
        submitting = true;
        submit.disabled = true;
    });
    window.addEventListener('pageshow', () => {
        submitting = false;
        submit.disabled = false;
    });
})();
