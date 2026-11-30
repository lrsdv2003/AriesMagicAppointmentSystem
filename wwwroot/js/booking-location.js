(() => {
  'use strict';
  const form=document.getElementById('clientBookingWizard');
  if(!form)return;
  const el=id=>document.getElementById(id);
  const address=el('PartyVenue'), confirm=el('CustomerConfirmedLocation');
  const latitude=el('VenueLatitude'), longitude=el('VenueLongitude'), notice=el('venueSelectionNotice');
  const methods={Search:'Search result',MapPin:'Client-confirmed map location'};
  let method='Search', selected=null, map=null, pin=null, searchSeq=0;
  let onChange=()=>{}, onError=()=>{};
  const validCoordinates=(lat,lon)=>lat!==''&&lon!==''&&lat!=null&&lon!=null&&Number.isFinite(Number(lat))&&Number.isFinite(Number(lon));
  const hasCoordinates=()=>validCoordinates(latitude.value,longitude.value);
  function setMethod(next){method=next;el('VenueSelectionMethod').value=next;}
  function invalidate(){onChange();}
  function updateConfirmation(){
    confirm.disabled=!hasCoordinates()||(method==='Search'&&!selected?.isPrecise)||address.value.trim().length<(method==='MapPin'?5:1);
    if(confirm.disabled)confirm.checked=false;
    if(confirm.checked&&!confirm.disabled){notice.textContent='';el('pinCoordinates').textContent='';}
    else if(hasCoordinates()){notice.textContent=confirm.disabled?'Enter the venue name or address.':'Confirm the selected event location.';el('pinCoordinates').textContent='';}
  }
  function clearConfirm(){confirm.checked=false;updateConfirmation();invalidate();}
  function clearPin(){
    selected=null;latitude.value='';longitude.value='';
    if(pin){map.removeLayer(pin);pin=null;}
    el('pinCoordinates').textContent='';
  }
  function initializeMap(){
    if(map)return true;
    if(!window.L){el('venueMapSection').hidden=true;notice.textContent='Map unavailable. Select a precise search result or retry later.';return false;}
    el('venueMapSection').hidden=false;
    map=window.L.map('venuePinMap',{scrollWheelZoom:false}).setView([14.58125,121.1258],11);
    window.L.tileLayer('https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png',{
      maxZoom:19,attribution:'&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>'
    }).addTo(map);
    map.on('click',event=>{
      const {lat,lng}=event.latlng;
      if(map.getZoom()<15){map.setView([lat,lng],15);notice.textContent='Click the exact event location on the enlarged map.';return;}
      placePin(lat,lng,true);
    });
    requestAnimationFrame(()=>map?.invalidateSize());return true;
  }
  function placePin(lat,lon,declared){
    if(!validCoordinates(lat,lon))return;
    if(declared){searchSeq++;selected=null;setMethod('MapPin');el('venueResults').replaceChildren();}
    latitude.value=Number(lat).toFixed(7);longitude.value=Number(lon).toFixed(7);
    if(initializeMap()){
      if(!pin){
        pin=window.L.marker([lat,lon],{draggable:true,autoPan:true,title:'Selected event venue'}).addTo(map);
        pin.on('dragend',()=>{const point=pin.getLatLng();placePin(point.lat,point.lng,true);});
      }else pin.setLatLng([lat,lon]);
      map.setView([lat,lon],Math.max(map.getZoom(),15));
    }
    el('pinCoordinates').textContent='';
    notice.textContent='Confirm the selected event location.';
    clearConfirm();onError('');
  }
  function correctWithMap(){
    const center=hasCoordinates()?[Number(latitude.value),Number(longitude.value)]:null;
    searchSeq++;setMethod('MapPin');clearPin();el('venueResults').replaceChildren();
    if(initializeMap()){
      if(center)map.setView(center,Math.max(map.getZoom(),15));
      notice.textContent='Select the exact event location on the map.';
      el('venuePinMap').scrollIntoView?.({block:'nearest'});
    }
    clearConfirm();
  }
  function canCheck(silent=false){
    const fail=message=>{if(!silent)onError(message);return false;};
    if(!hasCoordinates()||method==='Search'&&!selected?.isPrecise)return fail('Select a precise search result or place an exact map pin.');
    if(address.value.trim().length<(method==='MapPin'?5:1))return fail('Enter the venue name or address.');
    if(!confirm.checked||confirm.disabled)return fail('Confirm the selected event location.');
    return true;
  }
  async function search(){
    const query=address.value.trim();
    if(query.length<3){onError('Enter at least three characters to search.');return;}
    const version=++searchSeq,list=el('venueResults'),button=el('findVenue');
    // New search must not reuse previously confirmed coordinates.
    setMethod('Search');clearPin();clearConfirm();button.disabled=true;list.textContent='Searching…';onError('');
    const controller=new AbortController(),timer=setTimeout(()=>controller.abort(),14000);
    try{
      const response=await fetch(form.dataset.searchUrl+'?query='+encodeURIComponent(query),{signal:controller.signal});
      if(!response.ok)throw new Error('Search unavailable');
      const results=await response.json();
      if(version!==searchSeq)return;
      list.replaceChildren();
      if(!Array.isArray(results))throw new Error('Invalid results');
      if(!results.length)list.textContent='No match. Enter the address and select the exact location on the map.';
      for(const result of results){
        if(!validCoordinates(result.latitude,result.longitude)||typeof result.displayName!=='string')continue;
        const option=document.createElement('button');option.type='button';option.className='cn-search-result';
        option.textContent=result.displayName+(result.isPrecise?'':' · Approximate area');
        option.addEventListener('click',()=>{
          if(version!==searchSeq)return;
          searchSeq++;list.replaceChildren();address.value=result.displayName;
          if(result.isPrecise){selected=result;setMethod('Search');placePin(result.latitude,result.longitude,false);}
          else{
            setMethod('MapPin');clearPin();
            if(initializeMap()){map.setView([result.latitude,result.longitude],15);notice.textContent='Approximate area. Select your exact venue on the map.';}
            clearConfirm();onError('');
          }
        });list.append(option);
      }
    }catch(e){
      if(version===searchSeq){list.replaceChildren();notice.textContent=map?'Search unavailable. You can enter the address and select the exact map location.':'Search and map unavailable. Try again later.';}
    }finally{clearTimeout(timer);button.disabled=false;}
  }
  function init(change,error){
    onChange=change;onError=error;
    // Restored draft coordinates are a preview only until explicitly selected again.
    const center=hasCoordinates()?[Number(latitude.value),Number(longitude.value)]:null;
    setMethod('Search');clearPin();
    if(initializeMap()&&center)map.setView(center,15);
    address.addEventListener('input',()=>{
      searchSeq++;el('venueResults').replaceChildren();
      if(method==='Search')clearPin(); // a new search address cannot inherit provider coordinates
      // A manually placed pin may be described/edited; confirmation is always reset.
      clearConfirm();onError('');
    });
    confirm.addEventListener('change',()=>{updateConfirmation();invalidate();});
    address.addEventListener('keydown',event=>{if(event.key==='Enter'){event.preventDefault();search();}});
    el('findVenue').addEventListener('click',search);
    clearConfirm();
  }
  function payload(){return {partyVenue:address.value,venueSelectionMethod:method,
    venueLatitude:latitude.value,venueLongitude:longitude.value,customerConfirmedLocation:confirm.checked?'true':'false'};}
  function key(){return [method,address.value,latitude.value,longitude.value,String(confirm.checked)].join('|');}
  window.AriesLocation={init,canCheck,payload,key,correctWithMap,method:()=>method,methodLabel:()=>methods[method]};
})();
