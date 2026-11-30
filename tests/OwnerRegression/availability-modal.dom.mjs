// Focused DOM checks with synthetic server responses; no network or database.
import assert from 'node:assert/strict';
import fs from 'node:fs';
const { JSDOM } = await import(process.env.JSDOM_MODULE || 'jsdom');
const source = fs.readFileSync('wwwroot/js/client-booking-wizard.js', 'utf8');
const tick = () => new Promise(resolve => setTimeout(resolve, 0));
const html = `<!doctype html><body>
<form id="clientBookingWizard" data-venue-url="/venue" data-schedule-url="/schedule">
<input name="__RequestVerificationToken" value="synthetic"><input id="EventDate" type="date"><input id="StartTime" type="time"><input id="PartyVenue" value="Fixture venue"><input id="VenueDirections"><input id="EventType"><input id="Motif"><input id="PartyTheme"><input id="CelebrantName"><input id="Age"><input id="PaxCount"><input id="ContactPerson"><input id="ContactNumber"><input id="AcceptTerms"><input type="radio" name="ServiceId" value="1">
<div class="cr-steps"><li></li><li></li><li></li><li></li></div>
<div data-step="0"><h2>Location</h2><button type="button" id="checkLocation" data-next>Check</button></div>
<div data-step="1"><h2>Package</h2></div><div data-step="2"><h2>Details</h2></div><div data-step="3"><h2>Review</h2></div>
<div id="wizardError"></div><div id="scheduleInlineStatus"></div><div id="locationResult"></div><div id="r2VenueQuote" hidden><span id="r2VenueDistance"></span><span id="r2VenueFee"></span></div><div id="checkedSchedule"></div>
<div id="bookingEstimate"><div id="summaryContent"></div></div><div id="reviewPricing"></div>
<div id="summaryPackage"></div><div id="summaryBase"></div><div id="summaryDiscount"></div><div id="summaryTravel"></div><div id="summaryTotal"></div><div id="summaryTotalLabel"></div><div id="summaryTravelPendingNote"></div><div id="packageInclusions"></div><div id="customizePackage"></div>
</form>
<dialog id="bookingAvailabilityNotice"><h2 id="bookingAvailabilityTitle"></h2><p id="bookingAvailabilityDisclaimer"></p><button id="editAvailabilityDetails" type="button"></button><button id="closeAvailabilityX" type="button"></button><div id="bookingAvailabilitySummary" data-state="checking"><i id="bookingAvailabilityIcon"></i><p id="bookingAvailabilityStatus"></p><p id="bookingAvailabilityMessage"></p></div><div id="bookingAvailabilityDetails"></div><button id="retryAvailabilityNotice" type="button" hidden></button><button id="closeAvailabilityNotice" type="button"></button></dialog>
<script type="application/json" id="wizardPackages">[]</script><script type="application/json" id="wizardRemoved">[]</script><script type="application/json" id="wizardEventRules">{}</script>
</body>`;

function setup(venue, schedule = {available:true, availableIds:[1], message:'Schedule checked'}) {
  const dom = new JSDOM(html, {url:'http://fixture.test/', runScripts:'outside-only'});
  const w = dom.window, d = w.document;
  const dialog = d.getElementById('bookingAvailabilityNotice');
  dialog.showModal = () => { dialog.open = true; };
  dialog.close = () => { dialog.open = false; };
  let key = 'initial';
  w.AriesLocation = {init(change) { this.change = change; }, canCheck:()=>true,
    payload:()=>({partyVenue:d.getElementById('PartyVenue').value}), key:()=>key,
    methodLabel:()=> 'Search result'};
  w.fetch = async url => ({ok:true, headers:{get:()=> 'application/json'}, json:async()=>String(url).includes('/venue') ? venue : schedule});
  w.eval(source);
  d.getElementById('EventDate').value = '2027-02-01';
  d.getElementById('StartTime').value = '10:00';
  return {w,d,dialog, change() { key='changed'; w.AriesLocation.change(); }};
}
async function check(env) { env.d.getElementById('checkLocation').click(); await tick(); await tick(); }
const text = env => env.d.getElementById('bookingAvailabilityDetails').textContent;
const base = {success:true,isServiceable:true,status:'SERVICEABLE',displayName:'Fixture venue',distanceKm:12,travelFee:500,estimatedTravelTimeMinutes:24,usesPreviousEventLocation:false,serviceabilityReason:'Venue is serviceable'};

{
  const env=setup(base); await check(env);
  assert(env.dialog.open, 'explicit successful check opens a summary');
  assert(env.d.querySelector('[data-step="1"]').hidden,'summary must be accepted before advancing');
  assert.match(env.d.getElementById('r2VenueFee').textContent,/500/);
  assert.match(text(env), /Fixture venue/); assert.match(text(env), /12\.00/);
  assert.match(text(env), /500/); assert.match(text(env), /February 1, 2027/); assert(env.d.querySelector('.availability-travel-fee')); assert.match(env.d.getElementById('bookingAvailabilityDisclaimer').textContent,/not yet reserved/i);
  assert.equal(env.d.getElementById('bookingAvailabilitySummary').dataset.state,'success');
  assert(env.d.querySelector('#bookingAvailabilityDetails dt i[aria-hidden="true"]'), 'decorative row icons are hidden from assistive technology');
  env.d.getElementById('closeAvailabilityNotice').click();assert(!env.dialog.open,'summary closes on acceptance');assert(!env.d.querySelector('[data-step="1"]').hidden,'acceptance advances');
  env.w.close();
}
{
  const env=setup({...base, usesPreviousEventLocation:true, startingPointName:'Previous reserved booking', scheduleTravelTimeMinutes:35, availableTravelTimeMinutes:60}); await check(env);
  assert.match(text(env), /previous reserved booking/i); assert.match(text(env), /35/); assert.match(text(env), /60/);
  assert.match(text(env), /12\.00/); assert.match(text(env), /500/);
  env.w.close();
}
{
  const env=setup({...base,isServiceable:false,status:'NOT_SERVICEABLE',usesPreviousEventLocation:true,scheduleTravelTimeMinutes:null,availableTravelTimeMinutes:60,scheduleTravelReason:'Previous venue cannot be verified',serviceabilityReason:'Previous venue cannot be verified'}); await check(env);
  assert.match(env.d.getElementById('bookingAvailabilityMessage').textContent, /previous venue cannot be verified/i); assert(env.dialog.open);
  assert.equal(env.d.getElementById('bookingAvailabilitySummary').dataset.state,'error');
  assert(env.d.querySelector('[data-step="1"]').hidden, 'unverifiable route does not advance'); env.w.close();
}
{
  const env=setup({success:true,isServiceable:false,status:'NOT_SERVICEABLE',outsideCoverage:true,displayName:'Far venue',distanceKm:110,maximumServiceDistanceKm:100,travelFee:null,serviceabilityReason:'Outside coverage'}); await check(env);
  assert.match(env.d.getElementById('bookingAvailabilityMessage').textContent, /outside coverage/i); assert.match(text(env), /110\.00/); assert.match(text(env), /100\.00/);
  assert(!env.d.getElementById('locationResult').textContent.includes('Outside coverage'), 'the modal warning is not repeated outside it');
  assert(!env.d.getElementById('wizardError').textContent.includes('Outside coverage'), 'the modal warning is not duplicated in the wizard error');
  assert.equal(env.d.getElementById('bookingAvailabilitySummary').dataset.state,'error');
  assert.match(env.d.getElementById('closeAvailabilityNotice').textContent,/change venue/i);
  assert(!/NaN|undefined|null/.test(text(env)), 'optional values are safe'); env.w.close();
}
{
  const env=setup(base), field=env.d.getElementById('PartyVenue');
  const hiddenSearch=env.d.createElement('div'); hiddenSearch.dataset.locationPanel='Search'; hiddenSearch.hidden=true;
  field.parentNode.insertBefore(hiddenSearch,field); hiddenSearch.append(field); field.value=''; field.required=true;
  env.w.AriesLocation.canCheck=()=>{env.d.getElementById('wizardError').textContent='Place a map pin and provide a venue description or address.';return false;};
  await check(env);
  assert.match(env.d.getElementById('wizardError').textContent,/venue description/i,'hidden search input does not suppress the actionable map-pin validation');
  env.w.close();
}
{
  const env=setup(base); let resolveVenue;
  env.w.fetch = url => String(url).includes('/venue') ? new Promise(resolve => { resolveVenue=resolve; }) : Promise.resolve({ok:true,headers:{get:()=> 'application/json'},json:async()=>({available:true,availableIds:[1],message:'Schedule checked'})});
  env.d.getElementById('checkLocation').click(); env.change();
  resolveVenue({ok:true,headers:{get:()=> 'application/json'},json:async()=>base}); await tick(); await tick();
  assert(!text(env).includes('Fixture venue'), 'stale response cannot render old venue'); env.w.close();
}
{
  const env=setup({...base,isServiceable:false,status:'LOCATION_UNVERIFIED',distanceKm:null,travelFee:null,travelFeePending:true,requiresManualReview:true,serviceabilityReason:'Choose a precise venue or retry verification.'}); await check(env);
  assert.equal(env.d.getElementById('bookingAvailabilitySummary').dataset.state,'warning', 'unverified location uses warning presentation');
  assert.match(text(env),/location cannot be verified/i); assert(!text(env).includes('₱0.00'), 'unknown fee never renders as zero');
  assert.match(env.d.getElementById('closeAvailabilityNotice').textContent,/correct location/i);
  assert(!env.d.getElementById('retryAvailabilityNotice').hidden);
  assert(env.d.querySelector('[data-step="1"]').hidden, 'unverified location cannot advance');
  env.w.close();
}
{
  const env=setup({...base,travelFee:0,distanceKm:3}); await check(env);
  assert.match(text(env),/₱\s*0\.00/,'verified free fee is displayed as zero');
  assert.equal(env.d.getElementById('bookingAvailabilitySummary').dataset.state,'success');
  env.w.close();
}
{
  const env=setup({...base,isServiceable:false,status:'SCHEDULE_UNAVAILABLE',travelTimeInsufficient:true,serviceabilityReason:'Travel gap is insufficient.'}); await check(env);
  assert.match(text(env),/venue statusserviceable/i,'schedule failure does not incorrectly make the venue non-serviceable');
  assert.equal(env.d.getElementById('bookingAvailabilitySummary').dataset.state,'error');
  assert(env.d.querySelector('[data-step="1"]').hidden,'unavailable schedule cannot advance');
  env.w.close();
}
{
  const env=setup(base,{available:false,availableIds:[],message:'The chosen time is blocked.'}); await check(env);
  assert.match(env.d.getElementById('bookingAvailabilityMessage').textContent,/chosen time is blocked/i,'schedule conflict is not replaced by positive venue coverage text');
  assert.equal(env.d.getElementById('bookingAvailabilitySummary').dataset.state,'error');
  assert(env.d.querySelector('[data-step="1"]').hidden,'blocked schedule cannot advance');
  env.w.close();
}
{
  const env=setup(base); let calls=0;
  env.w.fetch=async url=>{if(String(url).includes('/venue'))calls++;return {ok:true,headers:{get:()=> 'application/json'},json:async()=>String(url).includes('/venue')?{...base,displayName:'New venue',distanceKm:20,travelFee:700}:{available:true,availableIds:[1],message:'Schedule checked'}};};
  env.d.getElementById('PartyVenue').value='New venue'; env.change();
  await new Promise(resolve=>setTimeout(resolve,650)); await tick();
  assert.equal(calls,1,'corrected confirmed location is rechecked automatically');
  assert.match(text(env),/New venue/); assert.match(text(env),/700/); assert(!env.dialog.open,'automatic recheck remains non-modal');
  env.w.close();
}
{
  const env=setup({...base,locationVerificationStatus:'ClientMapPin',venueSelectionMethod:'MapPin',displayName:'Client residence'}); await check(env);
  assert.match(text(env),/Client-confirmed map location/);
  assert.match(env.d.getElementById('locationResult').textContent,/Client-confirmed map location/);
  assert.doesNotMatch(env.d.getElementById('locationResult').textContent,/verified/i);
  env.w.close();
}
{
  const env=setup({...base,locationVerificationStatus:'ProviderVerified'}); await check(env);
  assert.match(text(env),/Verified address/);
  env.w.close();
}
{
  const reason='The selected area is outside the service area.';
  const env=setup({...base,isServiceable:false,status:'NOT_SERVICEABLE',outsideCoverage:true,travelFee:null,serviceabilityReason:reason}); await check(env);
  assert.equal(env.d.getElementById('bookingAvailabilityMessage').textContent,reason);
  assert(!text(env).includes(reason),'the same warning is not repeated in the details');
  env.w.close();
}
{
  const env=setup(base);
  env.w.fetch=async url=>String(url).includes('/venue')
    ? {ok:false,status:503,headers:{get:()=> 'application/json'},json:async()=>({message:'Location provider temporarily unavailable. Retry or use a map pin.'})}
    : {ok:true,headers:{get:()=> 'application/json'},json:async()=>({available:true,availableIds:[1],message:'Schedule checked'})};
  await check(env);
  assert.match(env.d.getElementById('bookingAvailabilityStatus').textContent,/temporary provider error/i);
  assert.match(env.d.getElementById('bookingAvailabilityMessage').textContent,/map pin/i);
  assert(!env.d.getElementById('retryAvailabilityNotice').hidden);
  env.w.close();
}
{
  const env=setup({success:true,isServiceable:false,status:'PROVIDER_UNAVAILABLE',distanceKm:null,travelFee:null,travelFeePending:true,serviceabilityReason:'Location search is temporarily unavailable. Retry or use a map pin.'});
  await check(env);
  assert.match(env.d.getElementById('bookingAvailabilityStatus').textContent,/temporary provider error/i);
  assert.match(env.d.getElementById('bookingAvailabilityMessage').textContent,/map pin/i);
  assert(!env.d.getElementById('retryAvailabilityNotice').hidden);
  env.w.close();
}
{
  const env=setup(base);env.d.getElementById('StartTime').dispatchEvent(new env.w.Event('change'));await tick();await tick();
  assert.match(env.d.getElementById('scheduleInlineStatus').textContent,/no schedule conflict/i);
  assert(!env.dialog.open,'date changes never open a modal');env.w.close();
}
console.log('PASS: synthetic availability and inline-status scenarios');
