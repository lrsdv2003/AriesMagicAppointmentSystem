import assert from 'node:assert/strict';
import fs from 'node:fs';
const { JSDOM } = await import(process.env.JSDOM_MODULE || 'jsdom');
const source = path => fs.readFileSync(path, 'utf8');
const tick = () => new Promise(resolve => setTimeout(resolve, 0));
async function setup(html) {
  const dom = new JSDOM(html, { url: 'https://localhost/', runScripts: 'outside-only' });
  const { window } = dom;
  if (window.document.readyState === 'loading') await new Promise(resolve => window.document.addEventListener('DOMContentLoaded', resolve, { once: true }));
  window.HTMLDialogElement.prototype.showModal = function() { this.setAttribute('open', ''); };
  window.HTMLDialogElement.prototype.close = function() { this.removeAttribute('open'); this.dispatchEvent(new window.Event('close')); };
  window.eval(source('wwwroot/js/aries-confirm.js'));
  return dom;
}

{
  const dom = await setup('<button id="opener">Open</button>');
  const { window } = dom, doc = window.document;
  doc.getElementById('opener').focus();
  const result = window.AriesConfirm.ask('<img src=x onerror=alert(1)>', { destructive: true });
  const dialog = doc.querySelector('.aries-confirm-dialog');
  assert.ok(dialog?.open && dialog.classList.contains('is-destructive'));
  assert.equal(dialog.querySelector('img'), null, 'messages are text, not HTML');
  assert.equal(doc.activeElement, dialog.querySelector('.aries-confirm-cancel'));
  dialog.querySelector('.aries-confirm-accept').focus();
  dialog.querySelector('.aries-confirm-accept').dispatchEvent(new window.KeyboardEvent('keydown',{key:'Tab',bubbles:true,cancelable:true}));
  assert.equal(doc.activeElement, dialog.querySelector('.aries-confirm-cancel'),'Tab wraps from the last control to the first');
  dialog.querySelector('.aries-confirm-cancel').dispatchEvent(new window.KeyboardEvent('keydown',{key:'Tab',shiftKey:true,bubbles:true,cancelable:true}));
  assert.equal(doc.activeElement, dialog.querySelector('.aries-confirm-accept'),'Shift+Tab wraps to the last control');
  dialog.querySelector('.aries-confirm-cancel').click();
  assert.equal(await result, false);
  assert.equal(doc.activeElement.id, 'opener');
  assert.equal(doc.querySelector('dialog'), null);
  dom.window.close();
}

{
  const dom = await setup('<form data-account-form data-confirm-remove-photo><button type="submit">Remove</button></form>');
  const { window } = dom, form = window.document.querySelector('form'), button = form.querySelector('button');
  let submissions = 0;
  form.requestSubmit = submitter => {
    const event = new window.SubmitEvent('submit', { bubbles: true, cancelable: true, submitter });
    if (form.dispatchEvent(event)) submissions++;
  };
  window.eval(source('wwwroot/js/internal-profile.js'));
  window.document.dispatchEvent(new window.Event('DOMContentLoaded'));
  form.requestSubmit(button);
  form.requestSubmit(button);
  assert.equal(submissions, 0);
  assert.equal(window.document.querySelectorAll('.aries-confirm-dialog').length, 1);
  window.document.querySelector('.aries-confirm-cancel').click();
  await tick();
  assert.equal(submissions, 0, 'cancellation must not submit');
  form.requestSubmit(button);
  window.document.querySelector('.aries-confirm-accept').click();
  await tick();
  assert.equal(submissions, 1, 'acceptance submits once');
  assert.equal(button.disabled, true);
  dom.window.close();
}

{
  const dom = await setup('<form id="clientFinalRefundForm"><div class="client-refund-fields"><select id="PaymentId"><option value="1" selected>BK-1 · ₱2,000.00</option></select><input id="GCashAccountName" value="Synthetic Client"><input id="refundAmount"></div><button type="submit">Submit</button></form>');
  const { window } = dom, form = window.document.querySelector('form'), button = form.querySelector('button');
  let submissions = 0;
  form.requestSubmit = submitter => {
    const event = new window.SubmitEvent('submit', { bubbles: true, cancelable: true, submitter });
    if (form.dispatchEvent(event)) submissions++;
  };
  window.eval(source('wwwroot/js/client-improvements-20261107.js'));
  window.eval(source('wwwroot/js/client-final-20261108.js'));
  form.requestSubmit(button);
  form.requestSubmit(button);
  assert.equal(window.document.querySelectorAll('.aries-confirm-dialog').length, 1);
  assert.match(window.document.querySelector('.aries-confirm-body').textContent, /Synthetic Client/);
  window.document.querySelector('.aries-confirm-accept').click();
  await tick();
  assert.match(window.document.querySelector('.aries-confirm-body').textContent, /does not guarantee approval/);
  window.document.querySelector('.aries-confirm-cancel').click();
  await tick();
  assert.equal(submissions, 0, 'either confirmation can cancel the refund');
  form.requestSubmit(button);
  window.document.querySelector('.aries-confirm-accept').click();
  await tick();
  assert.equal(submissions, 1, 'the confirmed refund submits exactly once');
  form.requestSubmit(button);
  assert.equal(submissions, 1, 'repeated submission is blocked');
  dom.window.close();
}

{
  const dom = await setup('<div class="admin-console"><form action="/Calendar/Block" method="post" data-admin-ajax data-admin-confirm="Block this date?"><button type="submit">Block</button><p class="admin-form-feedback"></p></form></div>');
  const { window } = dom, form = window.document.querySelector('form'), button = form.querySelector('button');
  let requests = 0;
  window.fetch = async () => { requests++; return { ok:true, json:async()=>({success:false,message:'Synthetic response'}) }; };
  form.requestSubmit = submitter => form.dispatchEvent(new window.SubmitEvent('submit', { bubbles:true, cancelable:true, submitter }));
  window.eval(source('wwwroot/js/admin-console.js'));
  form.requestSubmit(button); form.requestSubmit(button);
  assert.equal(window.document.querySelectorAll('.aries-confirm-dialog').length, 1);
  window.document.querySelector('.aries-confirm-cancel').click(); await tick();
  assert.equal(requests,0,'cancelled calendar action is not posted');
  form.requestSubmit(button); window.document.querySelector('.aries-confirm-accept').click(); await tick(); await tick();
  assert.equal(requests,1,'confirmed calendar action posts once');
  dom.window.close();
}

{
  const dom = await setup('<form data-personnel-confirm="Deactivate this Staff account?"><button type="submit">Deactivate</button></form>');
  const { window } = dom, form=window.document.querySelector('form'), button=form.querySelector('button');
  let submissions=0;
  form.requestSubmit=submitter=>{const event=new window.SubmitEvent('submit',{bubbles:true,cancelable:true,submitter});if(form.dispatchEvent(event))submissions++;};
  window.eval(source('wwwroot/js/personnel-accounts.js'));
  window.eval(source('wwwroot/js/owner-round1-20261109.js'));
  form.requestSubmit(button); form.requestSubmit(button);
  assert.equal(window.document.querySelectorAll('.aries-confirm-dialog').length,1);
  assert(window.document.querySelector('.aries-confirm-dialog').classList.contains('is-destructive'));
  window.document.querySelector('.aries-confirm-accept').click(); await tick();
  assert.match(window.document.querySelector('.aries-confirm-body').textContent,/Existing sessions may be revoked/);
  window.document.querySelector('.aries-confirm-cancel').click(); await tick();
  assert.equal(submissions,0,'cancelling the final personnel confirmation prevents submission');
  form.requestSubmit(button); window.document.querySelector('.aries-confirm-accept').click(); await tick();
  window.document.querySelector('.aries-confirm-accept').click(); await tick();
  assert.equal(submissions,1,'both personnel confirmations produce one submission');
  dom.window.close();
}

{
  const dom = await setup('<form id="clientBookingWizard"><input id="changed"></form><a href="#bookings" class="ultra-my-bookings-button">My bookings</a>');
  const { window } = dom, doc=window.document;
  window.eval(source('wwwroot/js/client-ultra-20261108.js'));
  window.eval(source('wwwroot/js/client-ultra-20261108.js'));
  doc.getElementById('changed').dispatchEvent(new window.Event('input',{bubbles:true}));
  doc.querySelector('a').click(); doc.querySelector('a').click();
  assert.equal(doc.querySelectorAll('.aries-confirm-dialog').length,1,'repeated navigation opens only one confirmation');
  doc.querySelector('.aries-confirm-cancel').click(); await tick();
  assert.equal(window.location.hash,'','cancelled navigation stays on the form');
  doc.querySelector('a').click(); doc.querySelector('.aries-confirm-accept').click(); await tick(); await tick();
  assert.equal(window.location.hash,'#bookings','confirmed navigation reaches the link');
  dom.window.close();
}

console.log('PASS: confirmation text, focus, cancellation, validation and single-submit checks');
