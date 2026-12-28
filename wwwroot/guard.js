// Person detection and movement analysis run locally in the browser.
// Only an alert JPEG leaves the browser; the full video is never uploaded.
let guardStream=null, guardTimer=null, guardAudio=null, guardSoundTimer=null;
let guardArmed=false, guardSampling=false, guardPrevious=null, guardLastPhoto=null;
let guardStarted=0, guardLastHeartbeat=0, guardStallSince=0;
let guardGeneration=0;
let guardLease=null;
window.emailGuardActive=()=>!!guardLease && guardArmed;
function revokeGuard(lease){
  if(!lease)return;
  return fetch('/api/guard/watch-stop',{method:'POST',keepalive:true,
    headers:{Authorization:'Guard '+lease.token}}).then(response=>{
      if(!response.ok)throw new Error();
    }).catch(()=>{
      if(!guardLease)guardStatus('Camera đã dừng. Không xác nhận được thu hồi phiên gửi ảnh, phiên sẽ tự hết hạn.');
    });
}
function detachGuard(){
  const lease=guardLease;
  guardLease=null;
  $('#guard-until').textContent='';
  return lease;
}
window.addEventListener('pagehide',()=>{if(guardLease)disarmGuard();});
let guardRecipients=[], guardMailReady=false;
let guardStarting=false, guardPersonModel=null;
let guardPresence=createPresenceDetector();
let guardPersonPresent=false, guardPersonAlerted=false, guardPersonLastSeen=0;
let guardLastPersonPhoto=0, guardLastPersonMovement=0;
let guardScheduleEnabled=false, guardScheduleTimer=null;
let guardMailSerial=0, guardMailTimer=null, guardMailWait=null, guardMailState='idle', guardMailAttempts=0;
let guardMailRecoveryTimer=null, guardMailRecoveries=0, guardMailEventId=null, guardMailReuseEvent=false;
let guardRecoveryTimer=null, guardFrameTimer=null, guardFrameListener=null, guardFrameCallback=null, guardPlaybackToken=0;
let guardRecoveryAttempts=0, guardRecoverySerial=0, guardRecoveryBusy=false, guardAnalysisFailures=0;
const guardRecoveryLimit=3, guardMailLimit=4, guardMailRecoveryLimit=3, guardMailRecoveryDelay=60000;

// Keep the quick action available while scrolling without duplicating the
// primary action when it is already visible in the guard card.
if(typeof IntersectionObserver==='function') {
  new IntersectionObserver(entries=>{
    $('#guard-shortcut').hidden=entries[0].isIntersecting;
  },{threshold:0}).observe($('.guard-actions'));
} else $('#guard-shortcut').hidden=false;

function renderGuardControls() {
  const state=guardSoundTimer?'alarm':guardArmed?'armed':guardStarting?'busy':'off';
  const badge=$('#guard-state-badge'), shortcut=$('#guard-shortcut'), action=$('#guard-shortcut-action');
  badge.dataset.state=state;shortcut.dataset.state=state;
  badge.textContent=state==='alarm'?'Đang báo động':state==='armed'?'Đang canh phòng':state==='busy'?'Đang bật…':'Chưa bật';
  $('#guard-shortcut-label').textContent=badge.textContent;
  $('#guard-preview-state').textContent=state==='armed'?'Trực tiếp':state==='alarm'?'Có cảnh báo':state==='busy'?'Đang mở…':'Chưa bật';
  const emailReady=guardMailReady && guardRecipients.length>0;
  $('#protect-now').hidden=guardArmed||guardStarting||!!guardSoundTimer||guardScheduleEnabled;
  $('#guard-arm').hidden=guardArmed||!emailReady;
  action.textContent=guardArmed?'Dừng canh phòng':guardSoundTimer?'Tắt còi':guardStarting?'Đang bật…':'Bật camera';
  action.disabled=guardStarting || (guardScheduleEnabled && !guardArmed);
  $('#proof-choice').hidden=$('#protect-now').hidden || currentRole!=='owner' || $('#overnight')?.checked;
}

function guardStatus(message,success=false) {
  const el=$('#guard-status');el.textContent=message;el.className=success?'phone-status success':'phone-status';
  renderGuardControls();
}
async function refreshGuardSettings() {
  try {
    const settings=await api('/api/guard/settings');
    guardRecipients=settings.recipientEmails??(settings.recipientEmail?[settings.recipientEmail]:[]);guardMailReady=settings.mailReady;
    $('#guard-email').value=guardRecipients.join(', ');
    $('#guard-email-summary').textContent=guardRecipients.length===1?guardRecipients[0]:guardRecipients.length?guardRecipients.length+' email đã lưu':'Chưa có email';
    $('#guard-settings-form').querySelector('button').disabled=currentRole!=='owner';
    if(!guardArmed)guardStatus(currentRole==='owner'?'Giữ màn hình mở khi canh · Phiên đăng nhập 15 phút':'Canh tại chỗ · Không gửi hình ảnh');
  } catch(err) {$('#guard-email-summary').textContent='Không tải được';guardStatus(err.message||'Không tải được cấu hình email.');}
}
$('#guard-settings-form').addEventListener('submit',async event=>{
  event.preventDefault();
  const button=event.currentTarget.querySelector('button'), message=$('#guard-settings-status');
  button.disabled=true;
  try {
    const emails=[...new Set($('#guard-email').value.split(/[,;\n]+/).map(value=>value.trim()).filter(Boolean))];
    if(emails.length<1 || emails.length>5)throw new Error('Nhập từ 1 đến 5 email nhận cảnh báo.');
    const result=await api('/api/guard/settings',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({recipientEmails:emails})});
    guardRecipients=result.recipientEmails;message.className='status-message success';message.textContent='Đã lưu '+guardRecipients.length+' email nhận cảnh báo.';
    await refreshGuardSettings();
  } catch(err){message.className='status-message';message.textContent=err.message;button.disabled=false;}
});

function silenceGuard() {
  if(guardSoundTimer)clearInterval(guardSoundTimer);
  guardSoundTimer=null;$('#guard-silence').hidden=true;
  renderGuardControls();
}
function beepGuard() {
  if(!guardAudio)return;
  guardAudio.resume().then(()=>{
    const oscillator=guardAudio.createOscillator(), gain=guardAudio.createGain();
    oscillator.type='square';oscillator.frequency.setValueAtTime(740,guardAudio.currentTime);
    oscillator.frequency.setValueAtTime(940,guardAudio.currentTime+.12);
    gain.gain.setValueAtTime(.08,guardAudio.currentTime);
    gain.gain.exponentialRampToValueAtTime(.001,guardAudio.currentTime+.32);
    oscillator.connect(gain).connect(guardAudio.destination);
    oscillator.start();oscillator.stop(guardAudio.currentTime+.33);
  }).catch(()=>guardStatus('Có cảnh báo nhưng trình duyệt không phát được âm thanh.'));
}
function soundGuard() {
  if(guardSoundTimer)return;
  $('#guard-silence').hidden=false;beepGuard();guardSoundTimer=setInterval(beepGuard,900);
}
$('#guard-silence').onclick=silenceGuard;

function stopGuardStream() {
  guardGeneration++;
  if(guardTimer)clearInterval(guardTimer);guardTimer=null;
  guardStream?.getTracks().forEach(track=>track.stop());guardStream=null;
  const video=$('#guard-video');video.srcObject=null;video.hidden=true;
  $('#guard-placeholder').hidden=false;$('#guard-arm').hidden=false;$('#guard-disarm').hidden=true;
  $('#guard-zone').disabled=false;
  guardPrevious=null;guardLastPhoto=null;guardSampling=false;
  guardPersonPresent=false;guardPersonAlerted=false;guardPersonLastSeen=0;
  guardLastPersonPhoto=0;guardLastPersonMovement=0;
  renderGuardControls();
}
function clearMailRecovery(){
  if(guardMailRecoveryTimer)clearTimeout(guardMailRecoveryTimer);
  guardMailRecoveryTimer=null;
}
function scheduleMailRecovery(reason,generation){
  if((reason!=='person' && reason!=='person_approaching') || guardMailRecoveryTimer || guardMailRecoveries>=guardMailRecoveryLimit || !guardArmed)return;
  const serial=guardMailSerial;
  const eventId=guardMailReuseEvent?guardMailEventId:null;
  guardMailRecoveries++;
  guardMailRecoveryTimer=setTimeout(()=>{
    guardMailRecoveryTimer=null;
    if(serial!==guardMailSerial || generation!==guardGeneration || !guardArmed || !guardLease || guardMailState!=='failed' || !guardPersonPresent)return;
    guardMailState='sending';
    triggerGuard(reason,guardLastPhoto,guardLease,eventId);
  },guardMailRecoveryDelay);
}
function cancelGuardMail(){
  guardMailSerial++;
  if(guardMailTimer)clearTimeout(guardMailTimer);
  guardMailTimer=null;
  const wait=guardMailWait;guardMailWait=null;
  if(wait)wait();
  clearMailRecovery();guardMailRecoveries=0;
  guardMailEventId=null;guardMailReuseEvent=false;
  guardMailState='idle';guardMailAttempts=0;
}
function clearGuardFrameWatch(){
  guardPlaybackToken++;
  if(guardFrameTimer)clearTimeout(guardFrameTimer);
  guardFrameTimer=null;
  const video=$('#guard-video');
  if(guardFrameListener){video.removeEventListener('loadeddata',guardFrameListener);guardFrameListener=null;}
  if(guardFrameCallback!=null && typeof video.cancelVideoFrameCallback==='function'){
    video.cancelVideoFrameCallback(guardFrameCallback);
    guardFrameCallback=null;
  }
}
function cancelGuardRecovery(){
  guardRecoverySerial++;
  if(guardRecoveryTimer)clearTimeout(guardRecoveryTimer);
  guardRecoveryTimer=null;
  clearGuardFrameWatch();
  guardRecoveryAttempts=0;
}
function renderGuardLease(){
  if(!guardLease)return;
  const left=guardLease.until-Date.now();
  if(!(left>0))return;
  const mins=Math.max(1,Math.ceil(left/60000));
  const until=new Date(guardLease.until).toLocaleString('vi-VN');
  $('#guard-until').textContent=left<=15*60*1000
    ?'Sắp hết phiên gửi ảnh, còn khoảng '+mins+' phút (đến '+until+'). Hết giờ thì email cảnh báo dừng; camera không còn được bảo vệ qua email.'
    :'Phiên gửi ảnh đến '+until+' · còn khoảng '+mins+' phút. Giữ tab hiển thị và máy thức.';
}
function stopGuardQuietly(message,keepSchedule=false) {
  cancelGuardMail();cancelGuardRecovery();
  if(!keepSchedule)disableGuardSchedule();
  const lease=detachGuard();
  guardArmed=false;stopGuardStream();silenceGuard();guardStatus(message);
  return revokeGuard(lease);
}
function disarmGuard() {return stopGuardQuietly('Đã dừng canh phòng.');}
window.disarmGuard=disarmGuard;
$('#guard-disarm').onclick=()=>disarmGuard();
$('#guard-shortcut-action').onclick=()=>{
  if(guardStarting)return;
  if(guardArmed)disarmGuard();
  else if(guardSoundTimer)silenceGuard();
  else $('#protect-now').click();
};

function waitGuardRetry(serial,ms){
  return new Promise(resolve=>{
    guardMailWait=resolve;
    guardMailTimer=setTimeout(()=>{guardMailTimer=null;guardMailWait=null;resolve();},ms);
  });
}
function guardRetryDelay(attempt,response){
  const raw=response?.headers?.get?.('retry-after');
  if(raw!==undefined && raw!==null && String(raw).trim()!==''){
    const header=Number(raw);
    if(Number.isFinite(header) && header>=0 && header<=120)return Math.round(header*1000);
    const when=Date.parse(String(raw));
    if(Number.isFinite(when)){
      const wait=when-Date.now();
      if(wait>0 && wait<=120000)return wait;
    }
  }
  return Math.min(30000,1000*2**attempt)+Math.floor(Math.random()*250);
}
function finishGuardMail(reason,generation,message,success=false,state,recover=false,reuseEvent=false){
  guardMailState=state||(success?'sent':'failed');
  if((reason==='person'||reason==='person_approaching') && guardMailState==='sent')guardPersonAlerted=true;
  if(guardMailState==='sent'){clearMailRecovery();guardMailRecoveries=0;guardMailReuseEvent=false;}
  else guardMailReuseEvent=recover===true && reuseEvent===true;
  if(recover && guardMailState==='failed')scheduleMailRecovery(reason,generation);
  if(generation===guardGeneration)guardStatus(message,guardMailState==='sent');
}
function scheduleGuardRecovery(){
  if(!guardArmed || guardRecoveryTimer || guardRecoveryBusy || guardFrameTimer || document.hidden || $('#view-home').hidden)return;
  if(guardRecoveryAttempts>=guardRecoveryLimit){guardRecoveryAttempts=0;guardLost();return;}
  const serial=guardRecoverySerial, generation=guardGeneration, attempt=++guardRecoveryAttempts;
  guardStatus('Camera gián đoạn. Đang thử kết nối lại ('+attempt+'/'+guardRecoveryLimit+')…');
  const delay=Math.min(8000,500*2**(attempt-1))+Math.floor(Math.random()*200);
  guardRecoveryTimer=setTimeout(()=>{reopenGuard(serial,generation);},delay);
}
function releaseGuardStream(stream){
  stream?.getTracks().forEach(item=>item.stop());
  if(stream && guardStream===stream){
    guardStream=null;
    const video=$('#guard-video');
    if(video.srcObject===stream)video.srcObject=null;
  }
}
function confirmGuardRecovery(serial,generation,stream){
  const video=$('#guard-video'), track=stream?.getVideoTracks()[0];
  if(serial!==guardRecoverySerial || generation!==guardGeneration || !guardArmed || document.hidden || $('#view-home').hidden || guardStream!==stream)return false;
  if(!track || track.readyState!=='live' || video.readyState<2 || !(video.videoWidth>0) || !(video.videoHeight>0))return false;
  clearGuardFrameWatch();
  guardRecoveryAttempts=0;guardStallSince=0;guardAnalysisFailures=0;
  guardStatus('Đã kết nối lại camera.',true);
  return true;
}
function failGuardFrame(serial,generation,stream){
  clearGuardFrameWatch();
  if(serial!==guardRecoverySerial || generation!==guardGeneration || !guardArmed){
    if(stream && guardStream!==stream)stream.getTracks().forEach(item=>item.stop());
    return;
  }
  releaseGuardStream(stream);
  if(!document.hidden && !$('#view-home').hidden)scheduleGuardRecovery();
}
function watchGuardFrame(serial,generation,stream){
  clearGuardFrameWatch();
  const token=guardPlaybackToken, video=$('#guard-video');
  let playbackSettled=false;
  const onFrame=()=>{if(token===guardPlaybackToken && playbackSettled)confirmGuardRecovery(serial,generation,stream);};
  guardFrameListener=onFrame;
  video.addEventListener('loadeddata',onFrame);
  if(typeof video.requestVideoFrameCallback==='function')guardFrameCallback=video.requestVideoFrameCallback(()=>onFrame());
  guardFrameTimer=setTimeout(()=>{if(token===guardPlaybackToken)failGuardFrame(serial,generation,stream);},1500);
  let played;
  try{played=video.play();}
  catch{if(token===guardPlaybackToken)failGuardFrame(serial,generation,stream);return;}
  Promise.resolve(played).then(()=>{
    if(token!==guardPlaybackToken)return;
    playbackSettled=true;
    confirmGuardRecovery(serial,generation,stream);
  },()=>{if(token===guardPlaybackToken)failGuardFrame(serial,generation,stream);});
}
async function reopenGuard(serial,generation){
  guardRecoveryTimer=null;guardRecoveryBusy=true;
  let awaitingFrame=false;
  try {
    if(serial!==guardRecoverySerial || generation!==guardGeneration || !guardArmed || document.hidden || $('#view-home').hidden)return;
    let stream;
    try{stream=await navigator.mediaDevices.getUserMedia({video:{facingMode:{ideal:'user'}},audio:false});}
    catch(err){
      if(serial!==guardRecoverySerial || !guardArmed)return;
      const name=err&&err.name;
      if(name==='NotAllowedError'||name==='SecurityError')guardRecoveryAttempts=guardRecoveryLimit;
      return;
    }
    const track=stream.getVideoTracks()[0];
    if(serial!==guardRecoverySerial || generation!==guardGeneration || !guardArmed || document.hidden || $('#view-home').hidden){
      stream.getTracks().forEach(item=>item.stop());return;
    }
    if(!track || track.readyState!=='live'){stream.getTracks().forEach(item=>item.stop());return;}
    const previous=guardStream;guardStream=stream;
    previous?.getTracks().forEach(item=>item.stop());
    const video=$('#guard-video');video.srcObject=stream;video.hidden=false;$('#guard-placeholder').hidden=true;
    if(serial!==guardRecoverySerial || generation!==guardGeneration || !guardArmed || document.hidden || $('#view-home').hidden){releaseGuardStream(stream);return;}
    track.addEventListener('ended',()=>{
      if(generation!==guardGeneration || !guardArmed || guardStream!==stream)return;
      clearGuardFrameWatch();
      scheduleGuardRecovery();
    });
    awaitingFrame=true;
    watchGuardFrame(serial,generation,stream);
    return;
  } finally {
    const retry=!awaitingFrame && (!guardStream || guardStream.getVideoTracks()[0]?.readyState!=='live');
    const same=serial===guardRecoverySerial && generation===guardGeneration && guardArmed && !document.hidden && !$('#view-home').hidden;
    guardRecoveryBusy=false;
    if(retry && same)scheduleGuardRecovery();
  }
}
async function triggerGuard(reason,photo,lease=guardLease,reusedEventId=null) {
  if(!lease)return;
  const serial=++guardMailSerial;
  const generation=guardGeneration;
  const eventId=reusedEventId||crypto.randomUUID();
  let awaitingConfirmation=!!reusedEventId;
  guardMailEventId=eventId;
  if(reason==='camera_lost')soundGuard();
  if(serial===guardMailSerial && generation===guardGeneration)guardStatus(reason==='person_approaching'?'Có người đang di chuyển. Đang gửi ảnh qua email.':reason==='person'?'Phát hiện người! Đang gửi ảnh qua email.':reason==='motion'?'Có chuyển động! Đang gửi ảnh qua email.':'Camera bị ngắt! Đang gửi ảnh cuối và phát còi.');
  const camera=lease.camera;
  for(let attempt=0;attempt<guardMailLimit;attempt++){
    if(serial!==guardMailSerial)return;
    guardMailState=attempt===0?'sending':'pending';
    guardMailAttempts=attempt+1;
    const controller=typeof AbortController==='function'?new AbortController():null;
    const abortTimer=controller?setTimeout(()=>controller.abort(),20000):0;
    let response=null;
    try {
      response=await fetch('/api/guard/watch-photo?reason='+reason+'&camera='+camera,{
        method:'POST',
        headers:{'Content-Type':'image/jpeg',Authorization:'Guard '+lease.token,'X-Guard-Event-ID':eventId},
        body:photo||new Blob([],{type:'image/jpeg'}),
        signal:controller?controller.signal:undefined});
    } catch {response=null;}
    finally {if(abortTimer)clearTimeout(abortTimer);}
    if(serial!==guardMailSerial)return;
    if(!response){
      if(attempt===guardMailLimit-1){finishGuardMail(reason,generation,'Cảnh báo đã kích hoạt nhưng gửi email thất bại: mất kết nối hoặc hết thời gian chờ.',false,undefined,true,awaitingConfirmation);return;}
      if(generation===guardGeneration)guardStatus('Gửi email chưa xong. Sẽ thử lại ('+(attempt+1)+'/'+guardMailLimit+').');
      await waitGuardRetry(serial,guardRetryDelay(attempt,null));
      continue;
    }
    if(response.status===401 && guardLease===lease){
      guardMailState='failed';
      stopGuardQuietly('Phiên gửi ảnh đã hết hạn hoặc bị thu hồi. Đăng nhập và bật canh lại.');
      return;
    }
    const result=await response.json().catch(()=>({}));
    if(serial!==guardMailSerial)return;
    if(response.status===202 || result.status==='sending'){
      awaitingConfirmation=true;
      if(attempt===guardMailLimit-1){finishGuardMail(reason,generation,'Cảnh báo đã kích hoạt nhưng gửi email thất bại: máy chủ vẫn đang gửi.',false,undefined,true,true);return;}
      guardMailState='pending';
      if(generation===guardGeneration)guardStatus('Gửi email chưa xong. Sẽ thử lại ('+(attempt+1)+'/'+guardMailLimit+').');
      await waitGuardRetry(serial,guardRetryDelay(attempt,response));
      continue;
    }
    if(response.ok && result.sent===true && result.status==='sent'){
      finishGuardMail(reason,generation,result.hasPhoto?'Đã gửi email kèm ảnh.':'Đã gửi email báo camera ngắt; chưa có khung hình để đính kèm.',true,'sent');
      return;
    }
    if(response.ok && result.status==='unknown'){
      finishGuardMail(reason,generation,result.message||'Không xác nhận được email đã gửi. Không gửi lại để tránh thư trùng.',false,'unknown');
      return;
    }
    if(response.ok){
      if(result.sent===false || result.status==='failed')finishGuardMail(reason,generation,result.message||'Cảnh báo đã kích hoạt nhưng gửi email thất bại.');
      else finishGuardMail(reason,generation,'Không xác nhận được email đã gửi. Không gửi lại để tránh thư trùng.',false,'unknown');
      return;
    }
    const permanent=response.status===400||response.status===403||response.status===409||response.status===413||response.status===422;
    const retryable=response.status===202||response.status===408||response.status===429||response.status===502||response.status===503;
    if(permanent || !retryable || attempt===guardMailLimit-1){
      finishGuardMail(reason,generation,'Cảnh báo đã kích hoạt nhưng gửi email thất bại: '+(result.message||'HTTP '+response.status),false,undefined,!permanent && retryable,awaitingConfirmation);
      return;
    }
    if(generation===guardGeneration)guardStatus('Gửi email chưa xong. Sẽ thử lại ('+(attempt+1)+'/'+guardMailLimit+').');
    await waitGuardRetry(serial,guardRetryDelay(attempt,response));
  }
}
function guardLost() {
  if(!guardArmed)return;
  guardArmed=false;
  const photo=guardLastPhoto;
  disableGuardSchedule();
  cancelGuardMail();cancelGuardRecovery();
  stopGuardStream();
  const lease=detachGuard();
  triggerGuard('camera_lost',photo,lease).finally(()=>revokeGuard(lease));
}

async function guardSample() {
  if(guardLease && Date.now()>=guardLease.until){
    stopGuardQuietly('Đã hết 12 giờ canh qua email. Camera không còn được bảo vệ qua email. Đăng nhập và bật lại để tiếp tục.');
    return;
  }
  renderGuardLease();
  if(!guardArmed || guardSampling)return;
  const generation=guardGeneration;
  const video=$('#guard-video');
  if(document.hidden || $('#view-home').hidden){guardLost();return;}
  if(!guardStream || guardStream.getVideoTracks()[0]?.readyState!=='live'){scheduleGuardRecovery();return;}
  if(video.readyState<2) {
    if(!guardStallSince)guardStallSince=Date.now();
    if(Date.now()-guardStallSince>5000)scheduleGuardRecovery();
    return;
  }
  guardStallSince=0;
  if(guardFrameTimer || guardRecoveryBusy)return;
  if(guardRecoveryTimer || guardRecoveryAttempts)cancelGuardRecovery();
  const playback=guardPlaybackToken;
  guardSampling=true;
  try {
    const small=document.createElement('canvas');small.width=64;small.height=48;
    const smallContext=small.getContext('2d',{willReadFrequently:true});
    smallContext.drawImage(video,0,0,64,48);
    const rgba=smallContext.getImageData(0,0,64,48).data;
    const current=new Uint8Array(64*48);
    for(let i=0;i<current.length;i++) {
      const j=i*4;current[i]=(rgba[j]+rgba[j+1]+rgba[j+2])/3;
    }
    const previous=guardPrevious;
    guardPrevious=current;
    const photoCanvas=document.createElement('canvas');
    const scale=Math.min(1,640/video.videoWidth);
    photoCanvas.width=Math.max(1,Math.round(video.videoWidth*scale));
    photoCanvas.height=Math.max(1,Math.round(video.videoHeight*scale));
    photoCanvas.getContext('2d').drawImage(video,0,0,photoCanvas.width,photoCanvas.height);
    const photo=await new Promise(resolve=>photoCanvas.toBlob(resolve,'image/jpeg',.7));
    if(!photo || !guardArmed || generation!==guardGeneration || playback!==guardPlaybackToken)return;
    guardLastPhoto=photo;
    const people=await detectPeople(guardPersonModel,photoCanvas);
    if(!guardArmed || generation!==guardGeneration || playback!==guardPlaybackToken)return;
    const person=people.length>0;
    const durationSeconds=guardPresence(person,performance.now());
    if(durationSeconds) {
      const event={eventId:crypto.randomUUID(),cameraId:$('#guard-zone').value,type:'person_lingering',
        occurredAt:new Date().toISOString(),durationSeconds,plate:null};
      post('/api/gateway/events?live=1',event).catch(()=>{
        if(generation===guardGeneration)guardStatus('Không gửi được sự kiện người ở lâu. Kiểm tra kết nối.');
      });
    }
    const now=Date.now();
    if(person) {
      guardPersonPresent=true;guardPersonLastSeen=now;
    } else if(guardPersonPresent && now-guardPersonLastSeen>=5000) {
      guardPersonPresent=false;guardPersonAlerted=false;guardLastPersonPhoto=0;guardLastPersonMovement=0;
      if(guardMailState==='failed'||guardMailState==='sent'||guardMailState==='unknown'){guardMailState='idle';clearMailRecovery();guardMailRecoveries=0;}
    } else if(!person && !guardPersonPresent && now-guardPersonLastSeen>=5000 && (guardMailState==='failed'||guardMailState==='unknown'||guardMailState==='sent')) {
      guardPersonAlerted=false;guardMailState='idle';clearMailRecovery();guardMailRecoveries=0;
    }
    // Count changed pixels inside detected person boxes, not the whole scene.
    let personMoved=false;
    if(previous && person) {
      for(const item of people) {
        const [x,y,w,h]=item.bbox;
        const x0=Math.max(0,Math.floor(x/photoCanvas.width*64)), x1=Math.min(64,Math.ceil((x+w)/photoCanvas.width*64));
        const y0=Math.max(0,Math.floor(y/photoCanvas.height*48)), y1=Math.min(48,Math.ceil((y+h)/photoCanvas.height*48));
        let total=0, changedPixels=0;
        for(let py=y0;py<y1;py++)for(let px=x0;px<x1;px++) {
          const i=py*64+px;total++;
          if(Math.abs(current[i]-previous[i])>30)changedPixels++;
        }
        if(total && changedPixels/total>.08){personMoved=true;break;}
      }
    }
    if(personMoved)guardLastPersonMovement=now;
    guardAnalysisFailures=0;
    const mailBusy=guardMailState==='sending'||guardMailState==='pending';
    const mailClosed=mailBusy || guardMailState==='failed' || guardMailState==='unknown';
    const personAlert=person && !guardPersonAlerted && !mailClosed;
    const followup=person && guardPersonAlerted && guardMailState==='sent' && !mailBusy && guardLastPersonMovement>0 && now-guardLastPersonMovement<=1500 && now-guardLastPersonPhoto>=3000;
    if(personAlert || followup) {
      guardMailState='sending';guardLastPersonPhoto=now;
      triggerGuard(personAlert?'person':'person_approaching',photo);
    } else if(now-guardLastHeartbeat>=60000) {
      guardLastHeartbeat=now;
      post('/api/gateway/events',{eventId:crypto.randomUUID(),cameraId:$('#guard-zone').value,type:'heartbeat',occurredAt:new Date().toISOString(),durationSeconds:0,plate:null}).catch(()=>{});
    }
  } catch {
    if(!guardArmed || generation!==guardGeneration)return;
    guardAnalysisFailures++;
    if(guardAnalysisFailures<=3){guardStatus('Bộ nhận diện gặp lỗi tạm thời. Đang thử lại ('+guardAnalysisFailures+'/3)…');return;}
    stopGuardQuietly('Không thể phân tích hình ảnh; canh phòng đã dừng. Hãy thử bật lại.');
  }
  finally {guardSampling=false;}
}

// Motion-only phones and the dashboard don't need the person detector.
async function startGuardCamera() {
  const button=$('#guard-arm');
  if(guardStarting || guardArmed)return false;
  cancelGuardMail();cancelGuardRecovery();
  if(!guardMailReady || !guardRecipients.length){$('#guard-config').open=true;guardStatus('Cần cài email nhận cảnh báo trước khi bật canh phòng. Nếu đã cài, hãy kiểm tra email gửi trên máy chủ.');return false;}
  if(currentRole==='viewer'){guardStatus('Tài khoản chỉ xem không thể bật canh phòng.');return false;}
  guardStarting=true;button.disabled=true;guardStatus('Đang mở webcam…');
  const generation=guardGeneration;
  try {
    silenceGuard();
    disablePhoneSchedule();stopPhoneCamera();
    guardStatus('Đang tải bộ nhận diện người…');
    guardPersonModel=await getPersonDetector();
    guardPresence=createPresenceDetector();
    if(generation!==guardGeneration || document.hidden || $('#view-home').hidden)return false;
    const Audio=window.AudioContext||window.webkitAudioContext;
    if(!Audio)throw new Error('Trình duyệt không hỗ trợ phát còi.');
    guardAudio??=new Audio();await guardAudio.resume();
    const stream=await navigator.mediaDevices.getUserMedia({video:{facingMode:{ideal:'user'}},audio:false});
    if(generation!==guardGeneration || document.hidden || $('#view-home').hidden){stream.getTracks().forEach(track=>track.stop());throw new Error('Giữ màn hình giám sát hiển thị để bật canh phòng.');}
    guardStream=stream;
    $('#guard-zone').disabled=true;
    const camera=$('#guard-zone').value;
    const grant=await api('/api/guard/watch-start/'+encodeURIComponent(camera),{method:'POST'});
    const lease={camera,token:grant.token,until:Date.parse(grant.expiresAt)};
    if(!lease.token || !(lease.until>Date.now()) || generation!==guardGeneration ||
       document.hidden || $('#view-home').hidden || stream.getVideoTracks()[0]?.readyState!=='live'){
      if(lease.token)revokeGuard(lease);
      throw new Error('Không thể bắt đầu phiên gửi ảnh. Kiểm tra webcam và giờ máy rồi bật lại.');
    }
    guardLease=lease;
    renderGuardLease();
    guardArmed=true;guardPrevious=null;guardLastPhoto=null;
    guardStarted=Date.now();guardLastHeartbeat=guardStarted;guardStallSince=0;
    const video=$('#guard-video');video.srcObject=stream;video.hidden=false;$('#guard-placeholder').hidden=true;
    await video.play();
    if(generation!==guardGeneration || !guardArmed)return false;
    stream.getVideoTracks()[0].addEventListener('ended',()=>{if(generation===guardGeneration && guardArmed && guardStream===stream)scheduleGuardRecovery();});
    button.hidden=true;$('#guard-disarm').hidden=false;
    guardTimer=setInterval(guardSample,1000);guardStatus('Đang canh phòng. Giữ trang mở và màn hình laptop không ngủ.',true);
    guardSample();
    return true;
  } catch(err){stopGuardQuietly(err.message||'Không bật được camera.');return false;}
  finally {guardStarting=false;button.disabled=false;renderGuardControls();}
}
$('#guard-arm').onclick=()=>{if($('#cam-options'))$('#cam-options').open=false;if(guardScheduleEnabled)disableGuardSchedule();return startGuardCamera();};

function withinGuardSchedule(at=new Date()) {
  const start=$('#guard-schedule-start').value,end=$('#guard-schedule-end').value;
  if(!start || !end || start===end)return false;
  const minutes=value=>Number(value.slice(0,2))*60+Number(value.slice(3,5));
  const current=at.getHours()*60+at.getMinutes(),a=minutes(start),b=minutes(end);
  return a<b?current>=a && current<b:current>=a || current<b;
}
function disableGuardSchedule(message='Lịch đã tắt.') {
  guardScheduleEnabled=false;
  if(guardScheduleTimer)clearInterval(guardScheduleTimer);guardScheduleTimer=null;
  $('#guard-schedule-enable').hidden=false;$('#guard-schedule-disable').hidden=true;
  $('#guard-schedule').dataset.enabled='false';$('#guard-schedule-state').textContent='Chưa bật lịch';
  $('#guard-schedule-status').textContent=message;
  renderGuardControls();
}
async function checkGuardSchedule() {
  if(!guardScheduleEnabled)return;
  if(document.hidden || $('#view-home').hidden)return;
  if(!withinGuardSchedule()) {
    if(guardArmed || guardStarting)stopGuardQuietly('Ngoài khung giờ: camera đã dừng.',true);
    $('#guard-schedule-status').textContent='Đang chờ đến giờ bắt đầu; tab phải luôn hiển thị.';
    return;
  }
  if(!guardArmed && !guardStarting && !guardSoundTimer) {
    const started=await startGuardCamera();
    if(!started){disableGuardSchedule('Không thể tự bật webcam; lịch đã tắt. Kiểm tra quyền camera và thử lại.');return;}
  }
  $('#guard-schedule-status').textContent='Trong khung giờ canh phòng. Lịch sẽ dừng camera khi hết giờ.';
}
$('#guard-schedule-enable').onclick=async()=>{
  const start=$('#guard-schedule-start').value,end=$('#guard-schedule-end').value;
  if(!start || !end || start===end){$('#guard-schedule-status').textContent='Chọn giờ bắt đầu và kết thúc khác nhau.';return;}
  if(!guardMailReady || !guardRecipients.length){$('#guard-config').open=true;$('#guard-schedule-status').textContent='Cần lưu email nhận cảnh báo trước khi bật lịch.';return;}
  if(currentRole==='viewer'){$('#guard-schedule-status').textContent='Tài khoản chỉ xem không thể bật lịch.';return;}
  if(document.hidden || $('#view-home').hidden){$('#guard-schedule-status').textContent='Mở trang giám sát để bật lịch.';return;}
  const button=$('#guard-schedule-enable');button.disabled=true;
  try {
    const Audio=window.AudioContext||window.webkitAudioContext;
    if(!Audio)throw new Error('Trình duyệt không hỗ trợ phát còi.');
    silenceGuard();
    guardAudio??=new Audio();await guardAudio.resume();
    if(!withinGuardSchedule()) {
      const probe=await navigator.mediaDevices.getUserMedia({video:{facingMode:{ideal:'user'}},audio:false});
      probe.getTracks().forEach(track=>track.stop());
    }
    guardScheduleEnabled=true;renderGuardControls();$('#guard-schedule-enable').hidden=true;$('#guard-schedule-disable').hidden=false;
    $('#guard-schedule').dataset.enabled='true';$('#guard-schedule-state').textContent='Lịch đang bật';
    guardScheduleTimer=setInterval(checkGuardSchedule,10000);
    await checkGuardSchedule();
  } catch(err){disableGuardSchedule('Không bật được lịch: '+(err.message||'Kiểm tra quyền camera.'));}
  finally {button.disabled=false;}
};
$('#guard-schedule-disable').onclick=()=>{disableGuardSchedule();if(guardArmed)disarmGuard();else guardStatus('Đã tắt lịch canh phòng.');};
for(const id of ['#guard-schedule-start','#guard-schedule-end'])$(id).addEventListener('change',()=>{
  if(!guardScheduleEnabled)return;
  if(!$('#guard-schedule-start').value || !$('#guard-schedule-end').value || $('#guard-schedule-start').value===$('#guard-schedule-end').value){disableGuardSchedule('Giờ không hợp lệ; lịch đã tắt.');if(guardArmed)disarmGuard();return;}
  checkGuardSchedule();
});
$('#guard-test-siren').onclick=async()=>{
  const Audio=window.AudioContext||window.webkitAudioContext;
  if(!Audio){$('#guard-settings-status').textContent='Trình duyệt không hỗ trợ phát còi.';return;}
  guardAudio??=new Audio();await guardAudio.resume();beepGuard();
  $('#guard-settings-status').textContent='Đã phát còi thử một lần.';
};
document.addEventListener('visibilitychange',()=>{if(document.hidden)guardLost();else checkGuardSchedule();});
$('#guard-zone').addEventListener('change',()=>{guardPrevious=null;});
if(typeof startSignedIn==='undefined'||startSignedIn)refreshGuardSettings();
