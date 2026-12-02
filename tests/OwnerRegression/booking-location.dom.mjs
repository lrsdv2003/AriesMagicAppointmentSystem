// Selected server search results must remain usable when the map library is unavailable.
import assert from 'node:assert/strict';
import fs from 'node:fs';
const { JSDOM } = await import(process.env.JSDOM_MODULE || 'jsdom');
const html = `<!doctype html><form id="clientBookingWizard" data-search-url="/search">
<input id="VenueSelectionMethod" value="Search"><input id="PartyVenue" value="Fixture street">
<input id="VenueLatitude"><input id="VenueLongitude"><input id="CustomerConfirmedLocation" type="checkbox">
<textarea id="VenueDirections"></textarea>
<div id="venueMapSection"><div id="venuePinMap"></div></div><div id="pinCoordinates"></div>
<div id="venueResults"></div><div id="venueSelectionNotice"></div>
<button id="findVenue" type="button">Search</button></form>`;
const dom = new JSDOM(html, {url:'http://fixture.test/', runScripts:'outside-only', pretendToBeVisual:true});
const {window:w}=dom, d=w.document;
w.fetch=async()=>({ok:true,json:async()=>[{displayName:'Precise fixture street',latitude:14.59,longitude:121.08,isPrecise:true}]});
w.eval(fs.readFileSync('wwwroot/js/booking-location.js','utf8'));
w.AriesLocation.init(()=>{},()=>{});
d.getElementById('findVenue').click();
await new Promise(resolve=>setTimeout(resolve,0));
d.querySelector('#venueResults button').click();
d.getElementById('CustomerConfirmedLocation').checked=true;
assert.equal(d.getElementById('VenueLatitude').value,'14.5900000');
assert.equal(d.getElementById('VenueLongitude').value,'121.0800000');
assert(w.AriesLocation.canCheck(true),'confirmed precise result can be verified without an interactive map');
assert.equal(w.AriesLocation.payload().customerConfirmedLocation,'true','explicit confirmation is included in the check request');
w.close();

// Correct an approximate result by placing a customer-confirmed pin. Moving it
// again must invalidate the old confirmation and change the verification key.
const dom2=new JSDOM(html,{url:'http://fixture.test/',runScripts:'outside-only',pretendToBeVisual:true});
const w2=dom2.window,d2=w2.document,events={};
const fakeMap={setView(){return this;},getZoom(){return 15;},on(name,handler){events[name]=handler;},invalidateSize(){},removeLayer(){}};
const fakeMarker={addTo(){return this;},on(){},setLatLng(){}};
w2.L={map:()=>fakeMap,tileLayer:()=>({addTo(){}}),marker:()=>fakeMarker};
w2.fetch=async()=>({ok:true,json:async()=>[{displayName:'Approximate barangay',latitude:14.66,longitude:121.02,isPrecise:false}]});
w2.eval(fs.readFileSync('wwwroot/js/booking-location.js','utf8'));
w2.AriesLocation.init(()=>{},()=>{});
d2.getElementById('findVenue').click();await new Promise(resolve=>setTimeout(resolve,0));
d2.querySelector('#venueResults button').click();
assert.equal(w2.AriesLocation.payload().venueLatitude,'','approximate search must not become a confirmed pin');
assert(d2.getElementById('CustomerConfirmedLocation').disabled,'approximate result requires an explicit map selection');
events.click({latlng:{lat:14.661, lng:121.021}});
assert.equal(w2.AriesLocation.method(),'MapPin');
assert.equal(d2.getElementById('VenueLatitude').value,'14.6610000');
assert.equal(d2.getElementById('VenueLongitude').value,'121.0210000');
assert.equal(d2.getElementById('CustomerConfirmedLocation').checked,false);
d2.getElementById('PartyVenue').value='Covered court near school';
d2.getElementById('PartyVenue').dispatchEvent(new w2.Event('input',{bubbles:true}));
d2.getElementById('CustomerConfirmedLocation').checked=true;
assert(w2.AriesLocation.canCheck(true),'a described customer-confirmed pin can be checked');
const confirmedKey=w2.AriesLocation.key(), confirmedPayload=w2.AriesLocation.payload();
assert.equal(confirmedPayload.customerConfirmedLocation,'true');
assert.equal(confirmedPayload.partyVenue,'Covered court near school');
events.click({latlng:{lat:14.662,lng:121.022}});
assert.notEqual(w2.AriesLocation.key(),confirmedKey,'moving the pin invalidates the previous verified state');
assert.equal(d2.getElementById('CustomerConfirmedLocation').checked,false,'moving the pin requires renewed confirmation');
assert.equal(w2.AriesLocation.payload().customerConfirmedLocation,'false');
w2.close();
console.log('PASS: search fallback and client-confirmed map pin state');
