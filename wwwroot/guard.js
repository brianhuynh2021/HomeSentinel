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
function stopGuardQuietly(message,keepSchedule=false) {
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

async function triggerGuard(reason,photo,lease=guardLease) {
  if(!lease)return;
  const generation=guardGeneration;
  if(reason==='camera_lost')soundGuard();
  guardStatus(reason==='person_approaching'?'Có người đang di chuyển. Đang gửi ảnh qua email.':reason==='person'?'Phát hiện người! Đang gửi ảnh qua email.':reason==='motion'?'Có chuyển động! Đang gửi ảnh qua email.':'Camera bị ngắt! Đang gửi ảnh cuối và phát còi.');
  const camera=lease.camera;
  try {
    const response=await fetch('/api/guard/watch-photo?reason='+reason+'&camera='+camera,{
      method:'POST',headers:{'Content-Type':'image/jpeg',Authorization:'Guard '+lease.token},
      body:photo||new Blob([],{type:'image/jpeg'})});
    if(response.status===401 && guardLease===lease){
      stopGuardQuietly('Phiên gửi ảnh đã hết hạn hoặc bị thu hồi. Đăng nhập và bật canh lại.');
      return;
    }
    const result=await response.json().catch(()=>({}));
    if(!response.ok)throw new Error(result.message||'HTTP '+response.status);
    if(generation===guardGeneration)guardStatus(result.hasPhoto?'Đã gửi email kèm ảnh.':'Đã gửi email báo camera ngắt; chưa có khung hình để đính kèm.',true);
  } catch(err) {if(generation===guardGeneration)guardStatus('Cảnh báo đã kích hoạt nhưng gửi email thất bại: '+err.message);}
}
function guardLost() {
  if(!guardArmed)return;
  guardArmed=false;
  const photo=guardLastPhoto;
  disableGuardSchedule();
  stopGuardStream();
  const lease=detachGuard();
  triggerGuard('camera_lost',photo,lease).finally(()=>revokeGuard(lease));
}

async function guardSample() {
  if(guardLease && Date.now()>=guardLease.until){
    stopGuardQuietly('Đã hết 12 giờ canh qua email. Đăng nhập và bật lại để tiếp tục.');
    return;
  }
  if(!guardArmed || guardSampling)return;
  const generation=guardGeneration;
  const video=$('#guard-video');
  if(!guardStream || guardStream.getVideoTracks()[0]?.readyState!=='live' || document.hidden || $('#view-home').hidden){guardLost();return;}
  if(video.readyState<2) {
    if(!guardStallSince)guardStallSince=Date.now();
    if(Date.now()-guardStallSince>5000)guardLost();
    return;
  }
  guardStallSince=0;guardSampling=true;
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
    if(!photo || !guardArmed || generation!==guardGeneration)return;
    guardLastPhoto=photo;
    const people=await detectPeople(guardPersonModel,photoCanvas);
    if(!guardArmed || generation!==guardGeneration)return;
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
    const personAlert=person && !guardPersonAlerted;
    const followup=person && guardPersonAlerted && guardLastPersonMovement>0 && now-guardLastPersonMovement<=1500 && now-guardLastPersonPhoto>=3000;
    if(personAlert || followup) {
      guardPersonAlerted=true;guardLastPersonPhoto=now;
      triggerGuard(personAlert?'person':'person_approaching',photo);
    } else if(now-guardLastHeartbeat>=60000) {
      guardLastHeartbeat=now;
      post('/api/gateway/events',{eventId:crypto.randomUUID(),cameraId:$('#guard-zone').value,type:'heartbeat',occurredAt:new Date().toISOString(),durationSeconds:0,plate:null}).catch(()=>{});
    }
  } catch {stopGuardQuietly('Không thể phân tích hình ảnh; canh phòng đã dừng. Hãy thử bật lại.');}
  finally {guardSampling=false;}
}

// Motion-only phones and the dashboard don't need the person detector.
async function startGuardCamera() {
  const button=$('#guard-arm');
  if(guardStarting || guardArmed)return false;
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
    $('#guard-until').textContent='Phiên gửi ảnh đến '+new Date(lease.until).toLocaleString('vi-VN')+' · Giữ tab hiển thị và máy thức.';
    guardArmed=true;guardPrevious=null;guardLastPhoto=null;
    guardStarted=Date.now();guardLastHeartbeat=guardStarted;guardStallSince=0;
    const video=$('#guard-video');video.srcObject=stream;video.hidden=false;$('#guard-placeholder').hidden=true;
    await video.play();
    if(generation!==guardGeneration || !guardArmed)return false;
    stream.getVideoTracks()[0].addEventListener('ended',()=>{if(generation===guardGeneration)guardLost();});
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
