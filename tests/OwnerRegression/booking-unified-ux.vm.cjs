// Dependency-free state-machine regression checks with fake DOM/server/Leaflet.
// These do not replace browser and SQL integration tests.
const assert=require('node:assert/strict'), vm=require('node:vm'), fs=require('node:fs');
const bookingView=fs.readFileSync('Views/Bookings/Create.cshtml','utf8');
const selector=bookingView.slice(bookingView.indexOf('cn-location-selector'),bookingView.indexOf('id="checkLocation"'));
assert.match(bookingView,/data-booking-ui-revision="premium-unified-v3"/);
assert.doesNotMatch(selector,/data-location-method|data-location-panel|cn-location-methods|Set a map pin|Enter manually|Search address/i);
for(const field of ['PartyVenue','VenueLatitude','VenueLongitude','VenueSelectionMethod','CustomerConfirmedLocation','VenueDirections'])assert.equal((selector.match(new RegExp('asp-for="'+field+'"','g'))||[]).length,field==='PartyVenue'?2:field==='VenueDirections'?2:1,'bound field/label count '+field);
assert(selector.indexOf('id="findVenue"')<selector.indexOf('id="venuePinMap"'));
assert(selector.indexOf('id="venuePinMap"')<selector.indexOf('asp-for="VenueDirections"'));
assert(selector.indexOf('asp-for="VenueDirections"')<selector.indexOf('asp-for="CustomerConfirmedLocation"'));
assert.match(bookingView,/id="bookingAvailabilityNotice"/);
console.log('PASS unified Razor markup: one address and map flow, no legacy mode buttons, premium summary retained');
const locationSource=fs.readFileSync('wwwroot/js/booking-location.js','utf8');
const wizardSource=fs.readFileSync('wwwroot/js/client-booking-wizard.js','utf8');
class El {
  constructor(){Object.assign(this,{value:'',textContent:'',checked:false,disabled:false,hidden:false,open:false,children:[],dataset:{},events:{},style:{},classList:{toggle(){}},attributes:{}});}
  addEventListener(k,f){(this.events[k]??=[]).push(f);}
  fire(k,event={}){for(const f of this.events[k]||[])f({preventDefault(){},...event});}
  click(){if(!this.disabled)this.fire('click');}
  replaceChildren(...c){this.children=c;} append(...c){this.children.push(...c);} get childNodes(){return this.children;} get childElementCount(){return this.children.length;}
  querySelectorAll(){return [];} querySelector(){return new El();} setAttribute(k,v){this.attributes[k]=v;} removeAttribute(k){delete this.attributes[k];} getAttribute(k){return this.attributes[k];}
  checkValidity(){return true;} closest(){return null;} focus(){} showModal(){this.open=true;} close(){this.open=false;this.fire('close');}
}
const tick=()=>new Promise(r=>setImmediate(r));
const pause=ms=>new Promise(r=>setTimeout(r,ms));
function context(ids){const e=Object.fromEntries(ids.split(/\s+/).map(id=>[id,new El()])); const c={document:{getElementById:id=>e[id]||null,createElement:()=>new El(),body:{style:{}}},setTimeout,clearTimeout,AbortController,URLSearchParams,requestAnimationFrame:f=>f(),location:{hash:''},history:{state:{},pushState(){},replaceState(){}},addEventListener(k,f){(this.events[k]??=[]).push(f);},events:{}};c.window=c;return {c,e};}
function locationFixture(results,withMap=true){
  const {c,e}=context('clientBookingWizard PartyVenue VenueSelectionMethod VenueLatitude VenueLongitude CustomerConfirmedLocation venueSelectionNotice venueMapSection venuePinMap pinCoordinates venueResults findVenue');
  e.PartyVenue.value='Private venue in Cainta'; e.clientBookingWizard.dataset.searchUrl='/search';
  let zoom=11, point, center, mapEvents={},markerEvents={};
  const map={setView(p,z){center=p;zoom=z;return this;},getZoom(){return zoom;},on(k,f){mapEvents[k]=f;},invalidateSize(){},removeLayer(){}};
  const marker={addTo(){return this;},on(k,f){markerEvents[k]=f;},setLatLng(p){point=p;},getLatLng(){return {lat:point[0],lng:point[1]};}};
  if(withMap)c.L={map:()=>map,tileLayer:()=>({addTo(){}}),marker:p=>{point=p;return marker;}};
  c.fetch=async()=>({ok:true,json:async()=>results});
  vm.runInNewContext(locationSource,c);let changes=0;c.AriesLocation.init(()=>changes++,()=>{});
  return {c,e,api:c.AriesLocation,mapEvents,markerEvents,zoom:()=>zoom,center:()=>center,changes:()=>changes};
}
const result=(precise=true)=>({displayName:precise?'Precise venue, Philippines':'Cainta, Rizal, Philippines',latitude:14.57802,longitude:121.12,isPrecise:precise});
async function select(f){f.e.findVenue.click();await tick();f.e.venueResults.children[0].click();}
function confirm(f){f.e.CustomerConfirmedLocation.checked=true;f.e.CustomerConfirmedLocation.fire('change');}
const response=value=>({ok:true,headers:{get:()=> 'application/json'},json:async()=>value});
function wizardFixture(venue,schedule={available:true,availableIds:[1],message:'Schedule checked'}){
  const {c,e}=context('clientBookingWizard PartyVenue EventDate StartTime EventType wizardPackages wizardEventRules wizardRemoved wizardError locationResult checkLocation checkedSchedule summaryContent bookingEstimate reviewPricing r2EventPreview r2SummaryTitle r2EventDate r2EventTime r2EventVenue r2EventAvailability r2AvailabilityStatus r2VenueQuote r2VenueDistance r2VenueFee summaryPackage summaryBase summaryDiscount summaryTravel summaryTotal summaryTotalLabel summaryTravelPendingNote summaryPeek packageInclusions customizePackage bookingAvailabilityNotice bookingAvailabilityDetails bookingAvailabilitySummary bookingAvailabilityIcon bookingAvailabilityStatus bookingAvailabilityMessage closeAvailabilityNotice closeAvailabilityX retryAvailabilityNotice editAvailabilityDetails bookingAvailabilityTitle bookingAvailabilityDisclaimer scheduleInlineStatus backButton');
  e.PartyVenue.value='Fixture venue'; e.EventDate.value='2027-02-01'; e.StartTime.value='10:00';
  e.wizardPackages.textContent='[]';e.wizardEventRules.textContent='{}';e.wizardRemoved.textContent='[]';e.bookingEstimate.parentElement=new El();
  const panels=[new El(),new El(),new El(),new El()]; const form=e.clientBookingWizard;
  form.querySelectorAll=s=>s==='[data-step]'?panels:s==='.cr-steps li'?panels:s==='[data-next]'?[e.checkLocation]:s==='[data-back]'?[e.backButton]:[];
  form.querySelector=s=>s.includes('__RequestVerificationToken')?{value:'fixture'}:null;
  form.dataset.venueUrl='/venue';form.dataset.scheduleUrl='/schedule';
  let key='initial',ready=false,calls=0;
  c.AriesLocation={init(change){this.change=change;},canCheck:()=>ready,key:()=>key,payload:()=>({partyVenue:e.PartyVenue.value}),methodLabel:()=> 'Search result'};
  c.fetch=async url=>{if(String(url).includes('/venue')){calls++;return response(venue);}return response(schedule);};
  vm.runInNewContext(wizardSource,c);
  return {c,e,panels,calls:()=>calls,ready(){ready=true;},change(){key+='x';c.AriesLocation.change();}};
}
(async()=>{
  let f=locationFixture([result(false)]);await select(f);assert.equal(f.api.method(),'MapPin');assert.equal(f.api.payload().venueLatitude,'');confirm(f);assert(!f.api.canCheck(true));
  f.mapEvents.click({latlng:{lat:14.579,lng:121.121}});confirm(f);assert(f.api.canCheck(true));assert.equal(f.e.venueSelectionNotice.textContent,'');assert.equal(f.e.pinCoordinates.textContent,'');assert.equal(f.api.payload().venueSelectionMethod,'MapPin');assert.equal(f.api.payload().venueLatitude,'14.5790000');
  let key=f.api.key();f.mapEvents.click({latlng:{lat:14.58,lng:121.122}});assert(!f.api.canCheck(true));assert.notEqual(f.api.key(),key);confirm(f);f.e.PartyVenue.value='Updated exact venue';f.e.PartyVenue.fire('input');assert(!f.api.canCheck(true));confirm(f);assert(f.api.canCheck(true));
  console.log('PASS approximate result requires explicit pin; pin/address edits reset confirmation');
  f=locationFixture([result(true)],false);await select(f);confirm(f);assert(f.api.canCheck(true));assert.equal(f.api.method(),'Search');f.api.correctWithMap();assert(!f.api.canCheck(true));
  f=locationFixture([result(false)],false);await select(f);confirm(f);assert(!f.api.canCheck(true));
  console.log('PASS precise search without map; approximate search without map fails closed');
  f=locationFixture([]);f.mapEvents.click({latlng:{lat:14.57,lng:121.12}});assert.equal(f.zoom(),15);assert.equal(f.api.payload().venueLatitude,'');f.mapEvents.click({latlng:{lat:14.57,lng:121.12}});confirm(f);assert(f.api.canCheck(true));
  console.log('PASS direct map workflow requires zoom and deliberate exact pin');
  f=locationFixture([]);let finish;f.c.fetch=()=>new Promise(r=>finish=r);f.e.findVenue.click();f.e.PartyVenue.value='Another venue';f.e.PartyVenue.fire('input');finish({ok:true,json:async()=>[result()]});await tick();assert.equal(f.e.venueResults.children.length,0);assert(!f.api.canCheck(true));
  console.log('PASS stale search response cannot restore old coordinates');
  const base={success:true,isServiceable:true,status:'SERVICEABLE',displayName:'Fixture venue',distanceKm:35,travelFee:500};
  let g=wizardFixture(base);await tick();assert(!g.e.bookingAvailabilityNotice.open);assert.match(g.e.scheduleInlineStatus.textContent,/no schedule conflict/i);g.e.StartTime.value='11:00';g.e.StartTime.fire('change');await tick();assert(!g.e.bookingAvailabilityNotice.open);assert.equal(g.calls(),0);
  g.ready();g.change();await pause(550);await tick();assert(!g.e.bookingAvailabilityNotice.open);assert.equal(g.e.locationResult.dataset.state,'success');assert.match(g.e.r2VenueFee.textContent,/500/);assert.equal(g.e.r2VenueDistance.textContent,'35.00 km');assert.equal(g.e.r2VenueQuote.hidden,false);const oldCalls=g.calls();g.e.checkLocation.click();await tick();assert.equal(g.calls(),oldCalls+1);assert(g.panels[1].hidden);assert(g.e.bookingAvailabilityNotice.open);assert.equal(g.e.bookingAvailabilityNotice.dataset.mode,'summary');assert.match(g.e.closeAvailabilityNotice.textContent,/continue to package/i);assert.match(g.e.bookingAvailabilityDisclaimer.textContent,/not yet reserved/i);g.e.closeAvailabilityNotice.click();assert.equal(g.panels[1].hidden,false);assert(!g.e.bookingAvailabilityNotice.open);g.e.backButton.click();assert(!g.panels[0].hidden);assert.equal(g.e.StartTime.value,'11:00');g.change();await pause(550);await tick();assert.equal(g.e.locationResult.dataset.state,'success');for(const cb of g.c.events.popstate)cb({state:{ariesConciergeStep:1}});assert(g.panels[1].hidden,'new background check cannot bypass accepting the new summary through browser Forward');
  console.log('PASS initial/date check and automatic success are silent; fresh explicit check requires summary acceptance; in-wizard Back preserves inputs');
  g=wizardFixture(base);g.ready();g.e.checkLocation.click();await tick();assert(g.e.bookingAvailabilityNotice.open);g.e.editAvailabilityDetails.click();assert(g.panels[1].hidden);assert(!g.e.bookingAvailabilityNotice.open);g.e.checkLocation.click();await tick();assert(g.e.bookingAvailabilityNotice.open);g.change();g.e.closeAvailabilityNotice.click();assert(g.panels[1].hidden);assert(!g.e.bookingAvailabilityNotice.open);assert(g.e.r2VenueQuote.hidden);
  console.log('PASS edit/dismiss does not advance and changed location invalidates open summary');
  g=wizardFixture(base,{available:true,availableIds:[],message:'Schedule checked'});g.ready();g.e.checkLocation.click();await tick();assert(g.e.bookingAvailabilityNotice.open);assert.equal(g.e.bookingAvailabilityNotice.dataset.mode,'blocking');assert.match(g.e.bookingAvailabilityMessage.textContent,/no available package/i);g.e.closeAvailabilityNotice.click();assert(g.panels[1].hidden);
  console.log('PASS empty package availability is a blocking outcome, not success');
  g=wizardFixture({...base,travelFee:0},{available:true,availableIds:[1],hasPendingReview:true,message:'Pending review'});g.ready();g.e.checkLocation.click();await tick();assert.equal(g.e.bookingAvailabilitySummary.dataset.state,'warning');assert.match(g.e.r2VenueFee.textContent,/0[.]00/);assert.match(g.e.bookingAvailabilityMessage.textContent,/under review/i);g.e.closeAvailabilityNotice.click();assert(!g.panels[1].hidden);
  console.log('PASS zero travel fee and pending-review caveat retain eligible preliminary continuation');
  g=wizardFixture({...base,isServiceable:false,status:'NOT_SERVICEABLE',outsideCoverage:true,travelFee:null,serviceabilityReason:'Outside service coverage'});g.ready();g.change();await pause(550);await tick();assert(!g.e.bookingAvailabilityNotice.open);assert.match(g.e.locationResult.textContent,/outside service coverage/i);assert(g.e.r2VenueQuote.hidden);g.e.checkLocation.click();await tick();assert(g.e.bookingAvailabilityNotice.open);assert(g.panels[1].hidden);assert.equal(g.e.bookingAvailabilitySummary.dataset.state,'error');
  console.log('PASS automatic errors stay inline; explicit outside-coverage check blocks with modal');
  g=wizardFixture(base,{available:false,availableIds:[],message:'Schedule conflict'});g.ready();g.e.checkLocation.click();await tick();assert(g.e.bookingAvailabilityNotice.open);assert(g.panels[1].hidden);assert.match(g.e.bookingAvailabilityMessage.textContent,/schedule conflict/i);
  console.log('PASS schedule conflict still blocks progression');
  const reasons=[['date-blocked','Date unavailable'],['daily-capacity','Daily booking limit reached'],['reserved-overlap','Existing reservation conflict'],['turnaround-conflict','Insufficient time between events'],['no-package','No package available']];
  for(const [reasonCode,label] of reasons){
    g=wizardFixture(base,{available:false,availableIds:[],reasonCode,message:'Specific server reason'});g.ready();g.e.checkLocation.click();await tick();
    assert.equal(g.e.bookingAvailabilityStatus.textContent,label);assert.equal(g.e.bookingAvailabilityMessage.textContent,'Specific server reason');assert(g.panels[1].hidden);
  }
  g=wizardFixture({...base,isServiceable:false,status:'SCHEDULE_UNAVAILABLE',travelTimeInsufficient:true,usesPreviousEventLocation:true,scheduleTravelReason:'Not enough travel time between events.'});g.ready();g.e.checkLocation.click();await tick();assert.equal(g.e.bookingAvailabilityStatus.textContent,'Travel time cannot be accommodated');assert.match(g.e.bookingAvailabilityMessage.textContent,/not enough travel time/i);assert(g.panels[1].hidden);
  console.log('PASS specific reason labels and travel distinction block progression');
  g=wizardFixture(base);g.ready();let resolve;g.c.fetch=url=>String(url).includes('/venue')?new Promise(r=>resolve=r):Promise.resolve(response({available:true,availableIds:[1],message:'Schedule checked'}));g.e.checkLocation.click();g.change();resolve(response(base));await tick();assert(g.e.r2VenueQuote.hidden);assert(g.panels[1].hidden);assert(!g.e.bookingAvailabilityNotice.open);
  console.log('PASS stale venue response cannot authorize old quote or progression');
})().catch(e=>{console.error(e);process.exitCode=1;});
