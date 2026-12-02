/* Ultra Final: payment-window display and workflow navigation protections. */
(()=>{"use strict";
const data=document.getElementById("ultraPaymentDeadlines"),booking=document.getElementById("BookingId"),label=document.getElementById("ultraPaymentDeadline");
if(data&&booking&&label){
 let deadlines={};
 try{deadlines=JSON.parse(data.textContent||"{}");}catch{}
 const render=()=>{
 const val=deadlines[booking.value];
 label.hidden=!val;
 label.textContent=val?"Initial payment proof deadline: "+val+". Upload a valid receipt before the deadline; Owner review may follow.":"";
 };
 booking.addEventListener("change",render);render();
}
for(const link of document.querySelectorAll(".ultra-my-bookings-button")){
 const form=document.querySelector("#clientBookingWizard,#clientPaymentForm,#clientRescheduleForm");
 if(!form||link.dataset.ariesNavigationGuard==='true')continue;
 link.dataset.ariesNavigationGuard='true';
 let dirty=false,pending=false;
 form.addEventListener("input",()=>{dirty=true});
 form.addEventListener("change",()=>{dirty=true});
 link.addEventListener("click",async event=>{
 if(!dirty)return;
 const message="Leave this form? Unsaved changes in your booking workflow will be lost.";
 // Keep native browser behavior for modified clicks that open another tab/window.
 if(event.ctrlKey||event.metaKey||event.shiftKey||event.altKey||event.button!==0||!window.AriesConfirm){
  if(!window.confirm(message))event.preventDefault();
  return;
 }
 event.preventDefault();
 if(pending)return;
 pending=true;
 const accepted=await window.AriesConfirm.ask(message,{title:"Leave this form?",acceptLabel:"Leave form"});
 pending=false;
 if(accepted&&link.isConnected){dirty=false;link.click();}
 });
}
})();
