(() => {
  'use strict';
  const form = document.getElementById('clientBookingWizard');
  if (!form) return;
  const $ = id => document.getElementById(id);
  if (location.hash.startsWith('#venue=') && !$('PartyVenue').value) {
    const venue = new URLSearchParams(location.hash.slice(1)).get('venue');
    if (venue?.length <= 500) $('PartyVenue').value = venue;
  }
  const terms = $('fullBookingTerms'), consent = $('termsModalConsent'), agree = $('confirmBookingTerms');
  let termsAccepted = false, previousOverflow = '';
  const termsText = $('bookingTermsText'), termsScrollHelp = $('termsScrollHelp');
  function updateTermsScrollGate(){
    if(!termsText || !consent || !agree)return;
    const atBottom = termsText.scrollTop + termsText.clientHeight >= termsText.scrollHeight - 4;
    const fitsWithoutScroll = termsText.scrollHeight <= termsText.clientHeight + 4;
    const reachedEnd = atBottom || fitsWithoutScroll;
    consent.disabled = !reachedEnd;
    if(!reachedEnd)consent.checked = false;
    agree.disabled = !reachedEnd || !consent.checked;
    if(termsScrollHelp)termsScrollHelp.hidden = reachedEnd;
  }
  function openTerms(){
    termsAccepted = false; $('AcceptTerms').value = 'false';
    consent.checked = false;consent.disabled = true;agree.disabled = true;
    if(termsText)termsText.scrollTop = 0;
    if(termsScrollHelp)termsScrollHelp.hidden = false;
    previousOverflow = document.body.style.overflow;
    terms.showModal();document.body.style.overflow = 'hidden';
    requestAnimationFrame(updateTermsScrollGate);
  }
  if(terms?.showModal){
    termsText?.addEventListener('scroll',updateTermsScrollGate,{passive:true});
    consent.addEventListener('change',()=>{agree.disabled=consent.disabled||!consent.checked;});
    terms.querySelectorAll('[data-close-terms]').forEach(b=>b.addEventListener('click',()=>terms.close()));
    terms.addEventListener('click',e=>{if(e.target===terms){const r=terms.getBoundingClientRect();if(e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom)terms.close();}});
    terms.addEventListener('close',()=>{
      document.body.style.overflow=previousOverflow||'';
      if(!termsAccepted)$('submitBooking')?.focus();
    });
    agree.addEventListener('click',()=>{
      if(!consent.checked)return;
      termsAccepted = true;
      $('AcceptTerms').value = 'true';
      terms.close();
      form.requestSubmit($('submitBooking'));
    });
  }
  const packages = JSON.parse($('wizardPackages').textContent);
  const eventRules = JSON.parse($('wizardEventRules').textContent);
  const restoredRemoved = new Set(JSON.parse($('wizardRemoved').textContent).map(Number));
  const panels = [...form.querySelectorAll('[data-step]')];
  const steps = [...form.querySelectorAll('.cr-steps li')];
  const money = value => new Intl.NumberFormat('en-PH', { style:'currency', currency:'PHP' }).format(value);
  let step = 0, venueSelection = '', verifiedKey = '', venueResult = null, availableIds = [], checking = false, searchVersion = 0;
  const key = () => [window.AriesLocation.key(),$('EventDate').value,$('StartTime').value].join('|');
  const selectedPackage = () => packages.find(p => p.Id === Number(form.querySelector('[name="ServiceId"]:checked')?.value));
  const removed = () => [...form.querySelectorAll('input[name="RemovedInclusionIds"]:not(:disabled)')].map(i=>Number(i.value));
  function error(message) { $('wizardError').textContent = message; $('wizardError').hidden = !message; }
  let furthestStep = 0, dirty = false, submitting = false, summaryKey = '', acceptedAvailabilityKey = '';
  let locationInitialized = false;
  const estimate = $('bookingEstimate'), quote = $('summaryContent');
  function show(index, focus = true, historyMode = 'push') {
    step = index; furthestStep = Math.max(furthestStep,index);
    form.classList.toggle('is-review', index === 3);form.classList.toggle('is-location', index === 0);
    panels.forEach((p,i) => p.hidden = i !== index);
    steps.forEach((s,i) => { s.classList.toggle('is-active',i === index); s.classList.toggle('is-done',i < index); if(i===index)s.setAttribute('aria-current','step');else s.removeAttribute('aria-current'); });
    if($('conciergeStep'))$('conciergeStep').textContent=`Step ${index+1} of 4 · ${['Location & date','Package','Event details','Review'][index]}`;
    if(estimate && quote){
      estimate.parentElement.hidden=index===3;
      (index===3?$('reviewPricing'):estimate).append(quote);
      quote.hidden=index===0;
      const eventPreview=$('r2EventPreview');
      if(eventPreview)eventPreview.hidden=index!==0;
      const title=$('r2SummaryTitle');
      if(title)title.textContent=index===0?'Your event':'Your estimate';
      if(index===0)updateEventPreview();
    }
    if(historyMode!=='none' && window.history)window.history[historyMode==='replace'?'replaceState':'pushState']({...window.history.state,ariesConciergeStep:index,ariesPreviousStep:historyMode==='replace'?window.history.state?.ariesPreviousStep:window.history.state?.ariesConciergeStep},'');
    error('');if(focus)panels[index].querySelector('h2').focus();
    if(index===3)review();
  }
  // In-wizard navigation is not abandonment. Keep the same live form and inputs.
  window.addEventListener('popstate',event=>{
    const index=event.state?.ariesConciergeStep;
    if(!Number.isInteger(index)||index<0||index>furthestStep)return;
    closeAvailabilityNotice();
    if(index>0&&(verifiedKey!==key()||acceptedAvailabilityKey!==key())){show(0,true,'replace');error('Check your venue and date again before continuing.');return;}
    show(index,true,'none');
  });
  form.addEventListener('input',()=>{dirty=true;});
  form.addEventListener('change',()=>{dirty=true;});
  // A genuine page exit uses the browser's native unsaved-changes protection.
  window.addEventListener('beforeunload',event=>{
    if(dirty&&!submitting){event.preventDefault();event.returnValue='';}
  });
  window.addEventListener('pageshow',()=>{submitting=false;});
  function participates(input) { return !input.disabled && !input.closest('[data-location-panel][hidden]'); }
  function valid(panel) { for (const input of panel.querySelectorAll('input,select')) { if(participates(input) && !input.checkValidity()) { input.setAttribute('aria-invalid','true'); input.reportValidity(); return false; } } return true; }
  async function json(url, options) { const response = await fetch(url, options); if(!response.headers.get('content-type')?.includes('application/json')) throw new Error('This check is unavailable. Please try again or sign in again.'); const result=await response.json(); if(!response.ok) { const error=new Error(result?.message || 'This check is unavailable. Please try again.');error.status=response.status;throw error; } return result; }
  let availabilityRequest = 0, automaticCheckTimer;
  function scheduleAutomaticCheck(){
    clearTimeout(automaticCheckTimer);
    automaticCheckTimer=setTimeout(()=>{
      if(step===0 && $('EventDate').value && $('StartTime').value && window.AriesLocation.canCheck(true))checkLocation(true);
    },500);
  }
  function invalidate() { if(locationInitialized)dirty=true; summaryKey=''; acceptedAvailabilityKey=''; availabilityRequest++; verifiedKey = ''; venueResult = null; availableIds = []; setLocationStatus('neutral','Confirm your venue to calculate the travel fee.'); $('bookingAvailabilityDetails')?.replaceChildren(); if($('bookingAvailabilityNotice')?.open)$('bookingAvailabilityNotice').close(); summary(); updateEventPreview(); scheduleAutomaticCheck(); }
  function setLocationStatus(state,message){ const status=$('locationResult'); status.dataset.state=state; status.textContent=message; }
  window.AriesLocation.init(invalidate,error);locationInitialized=true;
  const availabilityDialog = $('bookingAvailabilityNotice');
  const availabilityDetails = $('bookingAvailabilityDetails');
  const availabilityIcons = {
    'Event date & time': 'bi-calendar-event', 'Venue': 'bi-geo-alt', 'Venue status': 'bi-shield-check', 'Location': 'bi-geo',
    'Straight-line distance (approx.)': 'bi-signpost-split', 'Maximum serviceable distance': 'bi-signpost-split',
    'Travel fee from business location': 'bi-wallet2', 'Schedule travel starting point': 'bi-pin-map',
    'Estimated schedule travel time': 'bi-clock', 'Available travel time': 'bi-hourglass-split',
    'Travel feasibility': 'bi-info-circle', 'Venue explanation': 'bi-card-text',
    'Schedule travel explanation': 'bi-card-text', 'Schedule result': 'bi-calendar-check'
  };
  function setAvailabilityAppearance(state){
    const summary=$('bookingAvailabilitySummary'),icon=$('bookingAvailabilityIcon');
    if(summary)summary.dataset.state=state;
    if(icon)icon.className='bi '+({checking:'bi-hourglass-split',success:'bi-check-circle',warning:'bi-exclamation-triangle',error:'bi-x-circle'}[state]||'bi-info-circle');
  }
  // Native dialog focus can reach browser chrome at either end of the tab order.
  // Wrap only at the boundaries; preserve native navigation and scrollable content.
  availabilityDialog?.addEventListener('keydown',event=>{
    if(event.key!=='Tab'||!availabilityDialog.open)return;
    const controls=[...availabilityDialog.querySelectorAll('button:not([hidden]):not(:disabled)')];
    if(!controls.length){event.preventDefault();return;}
    const first=controls[0],last=controls[controls.length-1],current=document.activeElement;
    if(event.shiftKey&&(current===first||!availabilityDialog.contains(current))){event.preventDefault();last.focus();}
    else if(!event.shiftKey&&(current===last||!availabilityDialog.contains(current))){event.preventDefault();first.focus();}
  });
  function openAvailabilityNotice(){
    if(availabilityDialog?.showModal&&!availabilityDialog.open){availabilityDialog.showModal();$('closeAvailabilityX')?.focus();}
  }
  const numberAvailable=value=>value !== null && value !== undefined && value !== '' && Number.isFinite(Number(value));
  const locationUnverified=venue=>venue.status==='LOCATION_UNVERIFIED'||venue.status==='PENDING_LOCATION_REVIEW'||venue.status==='PROVIDER_UNAVAILABLE'||venue.travelFeePending===true;
  const outsideCoverage=venue=>venue.outsideCoverage===true;
  const locationLabel=venue=>venue.locationVerificationStatus==='ClientMapPin'||venue.venueSelectionMethod==='MapPin'
    ? 'Client-confirmed map location' : 'Verified address';
  function availabilityActions(kind){
    const close=$('closeAvailabilityNotice'),retry=$('retryAvailabilityNotice'),edit=$('editAvailabilityDetails');
    if(availabilityDialog)availabilityDialog.dataset.mode=kind==='continue'?'summary':'blocking';
    if($('bookingAvailabilityTitle'))$('bookingAvailabilityTitle').textContent=kind==='continue'?'Your event awaits.':kind==='outside'?'Outside our service area':kind==='location'?'Confirm your event location':kind==='schedule'?'Choose another schedule':'Booking Availability Notice';
    if($('bookingAvailabilityDisclaimer'))$('bookingAvailabilityDisclaimer').textContent=kind==='continue'?'Your slot is not yet reserved. Final availability is rechecked after package selection.':'Choose an eligible venue and schedule before continuing.';
    if(edit)edit.hidden=kind!=='continue';
    if(close)close.textContent=kind==='continue'?'Continue to package selection →':kind==='location'?'Correct location':kind==='outside'?'Change venue':kind==='schedule'?'Edit date or time':'Understood';
    if(close){close.dataset.action=kind;close.dataset.correctLocation=String(kind==='location'||kind==='outside');close.dataset.locationIssue=String(kind==='location');}
    if(retry)retry.hidden=kind!=='location';
  }
  function renderAvailability(venue, schedule, summaryMessage, eligible=false){
    if(!availabilityDetails)return;
    availabilityDetails.replaceChildren();
    const rows = [];
    const add = (label,value) => { if(value !== null && value !== undefined && value !== '') rows.push([label,String(value)]); };
    const numeric = numberAvailable;
    const minutes = value => numeric(value) ? `${Number(value)} minutes` : null;
    const unverified=locationUnverified(venue),outside=outsideCoverage(venue);
    {
      const date=new Date($('EventDate').value+'T12:00:00'),time=new Date('2000-01-01T'+$('StartTime').value);
      add('Event date & time',date.toLocaleDateString('en-PH',{month:'long',day:'numeric',year:'numeric'})+' · '+time.toLocaleTimeString('en-PH',{hour:'numeric',minute:'2-digit'}));
    }
    add('Venue',venue.displayName || $('PartyVenue').value);
    if(!eligible)add('Venue status',unverified ? 'Location cannot be verified' : outside ? 'Not serviceable' : 'Serviceable');
    if(!unverified)add('Location',locationLabel(venue));
    add('Straight-line distance (approx.)',numeric(venue.distanceKm) ? `${Number(venue.distanceKm).toFixed(2)} km` : null);
    if(outside && numeric(venue.maximumServiceDistanceKm))add('Maximum serviceable distance',`${Number(venue.maximumServiceDistanceKm).toFixed(2)} km`);
    if(!eligible&&!unverified && !outside)add('Travel fee from business location',numeric(venue.travelFee) ? money(Number(venue.travelFee)) : 'Not available');
    const previous = venue.usesPreviousEventLocation === true;
    if(!unverified && !outside && previous && (eligible||venue.status==='SCHEDULE_UNAVAILABLE'||venue.travelTimeInsufficient===true||!!venue.scheduleTravelReason)){
      add('Schedule travel starting point',previous ? 'Previous reserved booking' : (venue.startingPointName || 'Business location'));
      add('Estimated schedule travel time',minutes(previous ? venue.scheduleTravelTimeMinutes : venue.estimatedTravelTimeMinutes) || 'Not available');
      if(previous) add('Available travel time',minutes(venue.availableTravelTimeMinutes) || 'Not available');
      if(eligible) add('Travel feasibility','Sufficient at time of check');
    }
    if((unverified || outside || venue.status==='SCHEDULE_UNAVAILABLE') && venue.serviceabilityReason!==summaryMessage)add('Venue explanation',venue.serviceabilityReason);
    if(venue.scheduleTravelReason && venue.scheduleTravelReason !== venue.serviceabilityReason && venue.scheduleTravelReason !== summaryMessage) add('Schedule travel explanation',venue.scheduleTravelReason);
    if(!eligible&&!schedule.available&&schedule.message!==summaryMessage)add('Schedule result',schedule.message);
    const list=document.createElement('dl');
    for(const [label,value] of rows){
      const row=document.createElement('div'),term=document.createElement('dt'),detail=document.createElement('dd');
      const icon=document.createElement('i'),text=document.createElement('span');
      icon.className='bi '+(availabilityIcons[label]||'bi-info-circle');icon.setAttribute('aria-hidden','true');text.textContent=label;
      term.append(icon,text);detail.textContent=value;row.append(term,detail);list.append(row);
    }
    availabilityDetails.append(list);
    if(eligible){
      const fee=document.createElement('div'),caption=document.createElement('span'),amount=document.createElement('strong');
      fee.className='availability-travel-fee';caption.textContent='Travel fee · added to your package';amount.textContent=money(Number(venue.travelFee));fee.append(caption,amount);availabilityDetails.append(fee);
    }
  }
  function closeAvailabilityNotice(){if(availabilityDialog?.open)availabilityDialog.close();}
  $('closeAvailabilityNotice')?.addEventListener('click',()=>{
    const action=$('closeAvailabilityNotice').dataset.action;
    if(action==='continue'){
      if(step!==0||checking||!availabilityDialog?.open||!summaryKey||summaryKey!==key()||verifiedKey!==key()||!venueResult?.success||!venueResult.isServiceable||!availableIds.length||!window.AriesLocation.canCheck(true)){
        closeAvailabilityNotice();error('Your selection changed. Check availability again.');return;
      }
      acceptedAvailabilityKey=summaryKey;closeAvailabilityNotice();show(1);return;
    }
    dismissAvailabilityNotice();
    if(action==='location'){window.AriesLocation.correctWithMap?.();$('PartyVenue')?.focus();}
    else if(action==='outside')$('PartyVenue')?.focus();
    else if(action==='schedule')$('EventDate')?.focus();
  });
  $('editAvailabilityDetails')?.addEventListener('click',()=>{closeAvailabilityNotice();$('checkLocation')?.focus();});
  function dismissAvailabilityNotice(){if(checking){availabilityRequest++;summaryKey='';acceptedAvailabilityKey='';verifiedKey='';venueResult=null;availableIds=[];setLocationStatus('neutral','Check your venue and schedule again.');summary();updateEventPreview();}closeAvailabilityNotice();}
  $('closeAvailabilityX')?.addEventListener('click',dismissAvailabilityNotice);
  availabilityDialog?.addEventListener('cancel',event=>{event.preventDefault();dismissAvailabilityNotice();});
  availabilityDialog?.addEventListener('close',()=>{if(availabilityDialog.open)return;summaryKey='';if(!venueResult&&$('locationResult').dataset.state==='warning')setLocationStatus('error',$('bookingAvailabilityMessage').textContent);});
  $('retryAvailabilityNotice')?.addEventListener('click',()=>checkLocation());
  // A preliminary date check is independent of the full venue check. Neither
  // its result nor its completion order can authorize progression.
  let dateRequest=0;
  async function refreshAvailabilityNotice(){
    const date=$('EventDate').value,time=$('StartTime').value;
    const request=++dateRequest,status=$('scheduleInlineStatus');
    if(!status)return;
    const showStatus=(state,message)=>{status.dataset.state=state;status.textContent=message;};
    if(!date||!time){showStatus('neutral','');return;}
    showStatus('neutral','Checking schedule…');
    try{
      const result=await json(form.dataset.scheduleUrl+'?'+new URLSearchParams({date,startTime:time}));
      if(request!==dateRequest||date!==$('EventDate').value||time!==$('StartTime').value)return;
      if(result.status==='invalid'||!result.available)showStatus('error',result.message||'Choose another date or time.');
      else if(result.hasPendingReview)showStatus('warning','Other requests are pending review.');
      else showStatus('neutral','No schedule conflict found so far. Final check requires the venue and package.');
    }catch{
      if(request===dateRequest&&date===$('EventDate').value&&time===$('StartTime').value)showStatus('warning','Schedule check unavailable. Try again when continuing.');
    }
  }
  ['EventDate','StartTime'].forEach(id=>{
    $(id).addEventListener('change',()=>{invalidate();refreshAvailabilityNotice();});
  });
  function updateEventPreview(){
    const eventDate=$('EventDate')?.value;
    const date=eventDate?new Date(eventDate+'T12:00:00'):null;
    const time=$('StartTime')?.value;
    if($('r2EventDate'))$('r2EventDate').textContent=date&&!Number.isNaN(date.getTime())?date.toLocaleDateString('en-PH',{month:'short',day:'numeric',year:'numeric'}):'Choose an event date';
    if($('r2EventTime'))$('r2EventTime').textContent=time||'Choose a start time';
    if($('r2EventVenue'))$('r2EventVenue').textContent=venueResult?.displayName||$('PartyVenue')?.value||'Choose an event venue';
    if($('r2EventAvailability'))$('r2EventAvailability').textContent=venueResult?.success
      ?'Venue and preliminary schedule checked. Not a reservation.':'Venue not yet checked';
    if($('r2AvailabilityStatus'))$('r2AvailabilityStatus').dataset.state=venueResult?.success?'success':'neutral';
    if($('r2VenueQuote')){ $('r2VenueQuote').hidden=!venueResult||!numberAvailable(venueResult.distanceKm)||!numberAvailable(venueResult.travelFee); if(!$('r2VenueQuote').hidden){$('r2VenueDistance').textContent=Number(venueResult.distanceKm).toFixed(2)+' km';$('r2VenueFee').textContent=money(venueResult.travelFee);} }
  }
  for(const id of ['EventDate','StartTime','PartyVenue'])$(id)?.addEventListener('input',updateEventPreview);

  async function checkLocation(automatic=false){
    if(checking||step!==0||(automatic&&availabilityDialog?.open))return false;
    clearTimeout(automaticCheckTimer);
    if(automatic && [...panels[0].querySelectorAll('input,select')].some(input=>participates(input) && !input.checkValidity()))return false;
    if(!window.AriesLocation.canCheck()||!valid(panels[0]))return false;
    checking=true;summaryKey='';if(!automatic)acceptedAvailabilityKey='';$('checkLocation').disabled=true;const checkedKey=key(), request=++availabilityRequest;
    setLocationStatus('neutral','Checking venue and schedule…');error('');
    $('bookingAvailabilityStatus').textContent='Checking venue and schedule…';
    availabilityActions('normal');
    setAvailabilityAppearance('checking');
    $('bookingAvailabilityMessage').textContent='Please wait for the server results.';
    availabilityDetails?.replaceChildren();
    try{
      const payload={...window.AriesLocation.payload(),
        eventDate:$('EventDate').value,startTime:$('StartTime').value,
        __RequestVerificationToken:form.querySelector('[name="__RequestVerificationToken"]').value};
      const venuePromise=json(form.dataset.venueUrl,{method:'POST',body:new URLSearchParams(payload)});
      const schedulePromise=json(form.dataset.scheduleUrl+'?'+new URLSearchParams({
        date:$('EventDate').value,startTime:$('StartTime').value}));
      const [venue,schedule]=await Promise.all([venuePromise,schedulePromise]);
      if(step!==0||request!==availabilityRequest||checkedKey!==key())return false;
      const unverified=locationUnverified(venue),outside=outsideCoverage(venue);
      const missingQuote=!numberAvailable(venue.distanceKm)||!numberAvailable(venue.travelFee);
      const locationProblem=unverified||(!outside && missingQuote);
      const scheduleProblem=venue.status==='SCHEDULE_UNAVAILABLE'||venue.travelTimeInsufficient===true||((!venue.success||!venue.isServiceable)&&!outside&&!locationProblem)||!schedule.available||!Array.isArray(schedule.availableIds)||!schedule.availableIds.length;
      const eligible=!locationProblem&&!outside&&!scheduleProblem&&venue.success&&venue.isServiceable;
      const travelProblem=venue.status==='SCHEDULE_UNAVAILABLE'||venue.travelTimeInsufficient===true||(!venue.isServiceable&&!!venue.scheduleTravelReason&&!locationProblem&&!outside);
      const scheduleLabel=({'date-blocked':'Date unavailable','daily-capacity':'Daily booking limit reached','reserved-overlap':'Existing reservation conflict','turnaround-conflict':'Insufficient time between events','no-package':'No package available'})[schedule.reasonCode] || 'Schedule unavailable';
      availabilityActions(locationProblem?'location':outside?'outside':scheduleProblem?'schedule':eligible?'continue':'normal');
      $('bookingAvailabilityStatus').textContent=venue.status==='PROVIDER_UNAVAILABLE' ? 'Temporary provider error' : locationProblem ? 'Location confirmation required' : outside ? 'Venue is not serviceable' : scheduleProblem ? (!schedule.available?scheduleLabel:travelProblem?'Travel time cannot be accommodated':'Schedule unavailable') : schedule.hasPendingReview||venue.requiresManualReview ? 'Other requests may be pending review' : 'Preliminary availability';
      setAvailabilityAppearance(locationProblem?'warning':outside||scheduleProblem?'error':schedule.hasPendingReview||venue.requiresManualReview?'warning':'success');
      const blockedMessage=locationProblem||outside ? venue.serviceabilityReason :
        !schedule.available ? schedule.message : !Array.isArray(schedule.availableIds)||!schedule.availableIds.length ? 'No available package fits this schedule. Choose another date or time.' : venue.scheduleTravelReason||(travelProblem?venue.serviceabilityReason:null)||'This schedule cannot be confirmed. Please choose another date or time.';
      const summaryMessage=locationProblem||outside||scheduleProblem ? (blockedMessage||'Please check your selection and try again.') : (schedule.hasPendingReview||venue.requiresManualReview?'Your venue is within our service area. Other requests may still be under review.':'Your venue is within our service area. No schedule conflict has been detected so far.');
      $('bookingAvailabilityMessage').textContent=summaryMessage;
      renderAvailability(venue,schedule,summaryMessage,eligible);
      if(locationProblem)throw new Error(venue.serviceabilityReason||venue.message||'Choose a precise venue or retry location verification.');
      if(outside||!venue.success||!venue.isServiceable)
        throw new Error(blockedMessage||venue.message||'This location or schedule cannot be used.');
      if(scheduleProblem||!Array.isArray(schedule.availableIds)||!schedule.availableIds.length)throw new Error(blockedMessage||schedule.message||'Choose another schedule.');
      venueResult=venue;availableIds=Array.isArray(schedule.availableIds) ? schedule.availableIds : [];verifiedKey=checkedKey;
      setLocationStatus('success',locationLabel(venue)+' · '+Number(venue.distanceKm).toFixed(2)+' km straight-line · Travel fee: '+money(venue.travelFee));
      if(automatic)closeAvailabilityNotice();
      for(const option of form.querySelectorAll('[data-package-option]')){
        const input=option.querySelector('input');
        input.disabled=!availableIds.includes(Number(input.value));option.hidden=input.disabled;
        if(input.disabled)input.checked=false;
      }
      if(!selectedPackage())$('customizePackage').hidden=true;
      $('checkedSchedule').textContent=
        new Date($('EventDate').value+'T12:00:00').toLocaleDateString('en-PH',
        {month:'short',day:'numeric',year:'numeric'})+' · '+$('StartTime').value+' · '+(venue.displayName||$('PartyVenue').value);
      summary();updateEventPreview();
      if(!automatic){summaryKey=checkedKey;openAvailabilityNotice();if(!availabilityDialog?.open){summaryKey='';error('Availability summary is unavailable. Please reload and try again.');return false;}}
      return true;
    }catch(e){if(step!==0||request!==availabilityRequest||checkedKey!==key())return false;
      summaryKey='';acceptedAvailabilityKey='';verifiedKey='';venueResult=null;availableIds=[];error('');
      if(!availabilityDetails?.childElementCount){$('bookingAvailabilityStatus').textContent=e.status===503?'Temporary provider error':'Location confirmation required';$('bookingAvailabilityMessage').textContent=e.message;setAvailabilityAppearance('warning');availabilityActions('location');}
      setLocationStatus('error',e.message||'Check your venue and schedule again.');
      if(!automatic){openAvailabilityNotice();setLocationStatus('warning','Review the availability notice to continue.');}
      summary();updateEventPreview();return false;
    }finally{checking=false;$('checkLocation').disabled=false;if(checkedKey!==key())scheduleAutomaticCheck();}
  }

  function renderInclusions(restore = false) {
    const pack=selectedPackage();$('packageInclusions').replaceChildren();
    const inclusions=pack?.Inclusions||[];
    $('customizePackage').hidden=!inclusions.length;
    for(const inclusion of inclusions){
      const label=document.createElement('label');label.className='ultra-inclusion-item';
      const name=document.createElement('span');name.className='ultra-inclusion-name';name.textContent=inclusion.Name;
      const state=document.createElement('span');state.className='ultra-inclusion-state';
      if(inclusion.IsRemovable){
        const toggle=document.createElement('input');toggle.type='checkbox';toggle.className='ultra-inclusion-toggle';
        toggle.setAttribute('role','switch');toggle.checked=!(restore&&restoredRemoved.has(inclusion.Id));
        toggle.setAttribute('aria-label','Include '+inclusion.Name);
        const hidden=document.createElement('input');hidden.type='hidden';hidden.name='RemovedInclusionIds';hidden.value=inclusion.Id;hidden.disabled=toggle.checked;
        state.textContent=toggle.checked?'Included':'Removed';
        toggle.addEventListener('change',()=>{
          hidden.disabled=toggle.checked;
          if(removed().length>2){toggle.checked=true;hidden.disabled=true;error('You can remove no more than two optional inclusions.');}
          else error('');
          state.textContent=toggle.checked?'Included':'Removed';summary();
        });
        label.append(toggle,hidden);
      }else{
        label.classList.add('ultra-inclusion-locked');
        const icon=document.createElement('i');icon.className='bi bi-check-circle-fill';icon.setAttribute('aria-hidden','true');
        state.textContent='Included · required';label.append(icon);
      }
      label.append(name,state);$('packageInclusions').append(label);
    }
    summary();
  }
  form.querySelectorAll('[name="ServiceId"]').forEach(r => r.addEventListener('change', () => renderInclusions()));
  function summary(){
    const pack=selectedPackage(),discount=removed().length?2000:0;
    $('summaryPackage').textContent=pack?.Name||'Choose a package';
    $('summaryBase').textContent=pack?money(pack.Price):'—';
    $('summaryDiscount').textContent=pack?money(discount):'—';
    $('summaryTravel').textContent=venueResult&&numberAvailable(venueResult.travelFee)?money(venueResult.travelFee):'Check venue first';
    const subtotal=pack?Math.max(0,pack.Price-discount):null;
    const total=subtotal!==null&&venueResult
      ?money(Math.max(0,subtotal+Number(venueResult.travelFee))):'—';
    $('summaryTotal').textContent=total;
    $('summaryTotalLabel').textContent='Estimated total';
    $('summaryTravelPendingNote').hidden=true;
    if($('summaryPeek'))$('summaryPeek').textContent=!pack?'Choose an experience':venueResult?'Estimate ready':'Check venue first';
  }

  // The server sends the same eight-category policy used for validation and normalization.
  // Hidden inputs keep temporary draft values only in the browser. They are disabled on POST.
  function eventFields(){
    const type=$('EventType').value;
    const rule=eventRules[type]||null;
    const fields={
      motif: ['Motif',Boolean(rule?.ShowMotif),false],
      theme: ['PartyTheme',Boolean(rule?.ShowTheme),false],
      celebrant: ['CelebrantName',Boolean(rule?.ShowCelebrant),Boolean(rule?.RequireCelebrant)],
      age: ['Age',Boolean(rule?.ShowAge),Boolean(rule?.RequireAge)]
    };
    for(const [name,[id,visible,required]] of Object.entries(fields)){
      const holder=form.querySelector('[data-event-field="'+name+'"]');
      const input=$(id);
      if(!holder||!input)continue;
      holder.hidden=!visible;
      input.disabled=!visible;
      input.required=visible&&required;
      input.setAttribute('aria-required',String(visible&&required));
      if(!visible)input.removeAttribute('aria-invalid');
      input.setCustomValidity('');
    }
  }
  $('EventType').addEventListener('change',eventFields);
  function review() {
    const container = $('bookingReview'); container.replaceChildren();
    const date = new Date($('EventDate').value+'T12:00:00');
    const [hour,minute]=$('StartTime').value.split(':').map(Number),startMinutes=hour*60+minute;
    const endMinutes=startMinutes+(selectedPackage()?.DurationInHours||0)*60;
    const clock=value=>new Intl.DateTimeFormat('en-PH',{hour:'numeric',minute:'2-digit',timeZone:'UTC'}).format(new Date(Date.UTC(2000,0,1,0,value)));
    const scheduleTime=clock(startMinutes)+'–'+clock(endMinutes)+(endMinutes>=1440?' (next day)':'');
    const groups = [['Location & date',0,[['Venue',venueResult?.displayName||$('PartyVenue').value],['Nearby directions',$('VenueDirections').value||'None'],['Date',date.toLocaleDateString('en-PH',{year:'numeric',month:'long',day:'numeric'})],['Time',scheduleTime],['Duration',(selectedPackage()?.DurationInHours || 0)+' hours']]],['Package',1,[['Package',selectedPackage()?.Name || ''],['Package price',money(selectedPackage()?.Price||0)],['Customization discount',money(removed().length?2000:0)],['Removed inclusions',selectedPackage()?.Inclusions.filter(i=>removed().includes(i.Id)).map(i=>i.Name).join(', ') || 'None']]],['Event details',2,[['Event',$('EventType').value],['Guests',$('PaxCount').value],['Contact',$('ContactPerson').value],['Phone',$('ContactNumber').value]]]];
    for(const [id,label] of [['Motif','Motif'],['PartyTheme','Party theme'],['CelebrantName','Celebrant'],['Age','Age']]) if(!$(id).disabled && $(id).value) groups[2][2].push([label,$(id).value]);
    for(const [title,index,rows] of groups){
      const section=document.createElement('section');section.className='cn-review-block';
      const header=document.createElement('div');header.className='cn-review-heading';
      const heading=document.createElement('h3');heading.textContent=title;
      const edit=document.createElement('button');edit.type='button';edit.className='cn-edit';edit.textContent='Edit';edit.setAttribute('aria-label','Edit '+title);edit.onclick=()=>show(index);header.append(heading,edit);
      const dl=document.createElement('dl');for(const [label,value] of rows){const row=document.createElement('div'),dt=document.createElement('dt'),dd=document.createElement('dd');dt.textContent=label;dd.textContent=value;row.append(dt,dd);dl.append(row);}
      section.append(header,dl);container.append(section);
    }
  }
  form.querySelectorAll('[data-next]').forEach(button => button.addEventListener('click',async () => {
    error(''); if(!valid(panels[step])) return;
    button.disabled=true; const oldNodes=[...button.childNodes];button.textContent=step===0?'Checking availability…':'Checking…';
    try {
      if(step === 0) { await checkLocation(); return; }
      if(step === 1) { const pack=selectedPackage(); if(!pack) { error('Choose an available package.'); return; } const check=await json(form.dataset.scheduleUrl+'?'+new URLSearchParams({date:$('EventDate').value,startTime:$('StartTime').value,serviceId:pack.Id})); if(!check.available) { error(check.message); return; } if(step!==1 || selectedPackage()?.Id !== pack.Id || verifiedKey !== key() || acceptedAvailabilityKey !== key()) { error('Your selection changed. Please check it again before continuing.'); return; } }
      show(step+1);
    } catch(e) { error(e.message); } finally { button.disabled=false;button.replaceChildren(...oldNodes); }
  }));
  form.querySelectorAll('[data-back]').forEach(button=>button.addEventListener('click',()=>{
    if(step<=0)return;
    if(window.history.state?.ariesPreviousStep===step-1)window.history.back();
    else show(step-1,true,'replace');
  }));
  form.addEventListener('submit',event=>{
    if(form.getAttribute('aria-busy')==='true'){event.preventDefault();return;}
    if(step!==3||verifiedKey!==key()||acceptedAvailabilityKey!==key()){event.preventDefault();show(0);error('Check your location and date before submitting.');return;}
    for(let i=0;i<panels.length;i++){
      const invalid=[...panels[i].querySelectorAll('input,select,textarea')]
        .find(input=>!input.disabled&&!input.checkValidity());
      if(invalid){event.preventDefault();show(i);invalid.reportValidity();return;}
    }
    if(!termsAccepted){
      event.preventDefault();
      if(terms?.showModal){openTerms();return;}
      error('The Terms and Conditions dialog is unavailable. Please reload and try again.');return;
    }
    if($('AcceptTerms').value!=='true'){event.preventDefault();error('You must accept the Terms and Conditions.');return;}
    window.BookingExperience?.busy(form,event);
    if(!event.defaultPrevented){submitting=true;setTimeout(()=>{if(event.defaultPrevented)submitting=false;},0);}
  });
  renderInclusions(true); eventFields(); show(0,false,'replace');
  if(window.history?.replaceState)window.history.replaceState({...window.history.state,ariesConciergeStep:0,ariesPreviousStep:null},'');
  if($('EventDate')?.value&&$('StartTime')?.value)refreshAvailabilityNotice();
})();
