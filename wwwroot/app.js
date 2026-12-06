const $ = s => document.querySelector(s);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
function authHeaders(headers={}) { const token=sessionStorage.getItem('homesentinel-auth'); return {...headers,...(token?{Authorization:'Bearer '+token}:{})}; }
let currentRole=null;
function rememberIdentity(user){currentRole=user.role;try{sessionStorage.setItem('homesentinel-user',JSON.stringify(user));}catch{}const name=$('#account-name'),role=$('#account-role');if(name)name.textContent=user.username||'HomeSentinel';if(role)role.textContent=({owner:'Chủ nhà',member:'Thành viên',viewer:'Chỉ xem'})[user.role]||'Tài khoản';$('#account-action').textContent='Đăng xuất';}
try{const saved=JSON.parse(sessionStorage.getItem('homesentinel-user')||'null');if(saved && sessionStorage.getItem('homesentinel-auth'))rememberIdentity(saved);}catch{}
let loginPromise=null, authSuspended=sessionStorage.getItem('homesentinel-auth-paused')==='1';
function loginUser(force=false) {
  if(force){authSuspended=false;sessionStorage.removeItem('homesentinel-auth-paused');}
  if(authSuspended)return Promise.reject(new Error('Hãy đăng nhập để xem dữ liệu.'));
  if(loginPromise)return loginPromise;
  const dialog=$('#login-dialog'), form=$('#login-form'), error=$('#login-error'), submit=$('#login-submit');
  const localDemo=['localhost','127.0.0.1','[::1]'].includes(location.hostname);
  $('#login-username').value=localDemo?'demo':'';$('#login-password').value=localDemo?'local-demo-change-me':'';$('#login-tenant').value='';error.hidden=true;submit.disabled=false;
  loginPromise=new Promise((resolve,reject)=>{
    let busy=false;
    const cleanup=()=>{form.removeEventListener('submit',onSubmit);dialog.removeEventListener('cancel',onCancel);$('#login-cancel').removeEventListener('click',onCancel);$('#login-password').value='';if(dialog.open)dialog.close();};
    const onCancel=e=>{e?.preventDefault();if(busy)return;authSuspended=true;sessionStorage.setItem('homesentinel-auth-paused','1');cleanup();reject(new Error('Hãy đăng nhập để xem dữ liệu.'));};
    const onSubmit=async e=>{e.preventDefault();if(busy)return;busy=true;submit.disabled=true;error.hidden=true;
      try {
        const credentials={username:$('#login-username').value.trim(),password:$('#login-password').value};
        const tenant=$('#login-tenant').value.trim();if(tenant)credentials.tenantId=tenant;
        const response=await fetch('/api/auth/login',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(credentials)});
        if(response.status===429)throw new Error(`Đăng nhập quá nhiều lần. Thử lại sau ${response.headers.get('Retry-After')||'ít'} giây.`);
        if(response.status===503)throw new Error('Dịch vụ đăng nhập tạm thời không khả dụng. Hãy thử lại.');
        if(!response.ok)throw new Error('Tên đăng nhập, mật khẩu hoặc Household ID không đúng.');
        const session=await response.json();sessionStorage.setItem('homesentinel-auth',session.accessToken);rememberIdentity(session.user);cleanup();resolve(session);
      }catch(err){error.textContent=err.message||'Không thể kết nối. Hãy thử lại.';error.hidden=false;}
      finally{busy=false;submit.disabled=false;}
    };
    form.addEventListener('submit',onSubmit);dialog.addEventListener('cancel',onCancel);$('#login-cancel').addEventListener('click',onCancel);dialog.showModal();
  }).finally(()=>{loginPromise=null;});
  return loginPromise;
}
$('#account-action').addEventListener('click',async()=>{
  if(sessionStorage.getItem('homesentinel-auth')){sessionStorage.removeItem('homesentinel-auth');sessionStorage.removeItem('homesentinel-user');sessionStorage.removeItem('homesentinel-journey-id');sessionStorage.removeItem('homesentinel-journey-type');sessionStorage.setItem('homesentinel-auth-paused','1');location.reload();return;}
  try{await loginUser(true);refreshHome(true);refreshGateway();loadIncidents();}catch{}
});
async function api(path, options={}) {
  const usedToken=sessionStorage.getItem('homesentinel-auth');
  const send=()=>fetch(path,{...options,headers:authHeaders(options.headers||{})});
  let response=await send();
  if(response.status===401){
    const current=sessionStorage.getItem('homesentinel-auth');
    // A new session may belong to another household. Let the user initiate the write again.
    const writing = !['GET','HEAD'].includes((options.method || 'GET').toUpperCase());
    if (usedToken && writing) {
      if (!current || current === usedToken) await loginUser();
      throw new Error('Phiên đăng nhập đã thay đổi. Kiểm tra tài khoản rồi thực hiện lại thao tác.');
    }
    if(current && current!==usedToken)response=await send();
    if(response.status===401){await loginUser();response=await send();}
  }
  const text=await response.text();let data={};if(text){try{data=JSON.parse(text);}catch{if(response.ok)throw new Error('Dữ liệu từ máy chủ không hợp lệ.');}}
  if(!response.ok)throw new Error(data.message || data.error || (response.status===403?'Tài khoản không có quyền thực hiện thao tác này.':'Không thể xử lý yêu cầu.'));
  return data;
}
const post = (path, body) => api(path, {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body || {})});
const homeTypes={person_near_vehicle:'Người gần xe',unknown_vehicle:'Xe chưa nhận diện',vehicle_departed:'Xe rời khu vực',motion_detected:'Chuyển động',vehicle_detected_synthetic:'Phát hiện xe giả lập',heartbeat:'Heartbeat'};
let homeSnapshot; let knownHomeAlertIds=null; let notificationsEnabled=false;
let lastHomeUpdate = null; let homeRequestSequence = 0;
let cameraRenderKey=null, alertRenderKey=null;
function showHomeFreshness(stale) {
  const el = $('#home-freshness');
  el.classList.toggle('stale', stale);
  const last = lastHomeUpdate ? ' Lần cập nhật gần nhất: ' + lastHomeUpdate.toLocaleTimeString('vi-VN') + '.' : '';
  el.textContent = stale ? (authSuspended && !sessionStorage.getItem('homesentinel-auth') ? 'Đăng nhập để xem trạng thái camera.' : 'Chưa cập nhật được trạng thái camera; thông tin bên dưới có thể đã cũ.' + last) : 'Đã cập nhật trạng thái camera lúc ' + lastHomeUpdate.toLocaleTimeString('vi-VN') + '.';
}
async function refreshHome(updateRule=false){const sequence=++homeRequestSequence;try{const data=await api('/api/home');if(sequence!==homeRequestSequence)return;const loadRule=updateRule || !homeSnapshot;lastHomeUpdate=new Date();showHomeFreshness(false);homeSnapshot=data;const openAlerts=data.alerts.filter(a=>a.status==='open');if(knownHomeAlertIds && notificationsEnabled && Notification.permission==='granted')for(const alert of openAlerts)if(!knownHomeAlertIds.has(alert.id))new Notification('HomeSentinel · '+alert.title,{body:alert.zone+' · Mở ứng dụng để kiểm tra.'});knownHomeAlertIds=new Set(data.alerts.map(a=>a.id));$('#home-alert-count').textContent=data.alerts.filter(a=>a.status==='open').length;const cameraKey=JSON.stringify(data.cameras);if(cameraKey!==cameraRenderKey){cameraRenderKey=cameraKey;$('#home-cameras').innerHTML=data.cameras.map(c=>`<div class="card camera-card"><div class="camera-icon">⌁</div><div><strong>${esc(c.zone)}</strong><p>${esc(c.name)}</p><small class="${c.online?'online':'offline'}">${c.online?'● Đang gửi tín hiệu':'● Chưa có tín hiệu gần đây'}</small></div></div>`).join('');}const alertKey=JSON.stringify(data.alerts);if(alertKey!==alertRenderKey){alertRenderKey=alertKey;$('#home-alerts').innerHTML=data.alerts.map(a=>`<article class="home-alert"><div class="alert-symbol">!</div><div class="home-alert-body"><strong>${esc(a.title)}</strong><p>${esc(a.detail)}</p><small>${esc(a.zone)} · ${new Date(a.createdAt).toLocaleString('vi-VN',{timeZone:'Asia/Ho_Chi_Minh'})}</small><div class="home-actions">${a.status==='open'?`<button class="row-button" data-home-review="${esc(a.id)}" data-status="reviewed">Đã kiểm tra</button> <button class="row-button" data-home-review="${esc(a.id)}" data-status="false_alarm">Báo nhầm</button>`:`<span class="tag">${a.status==='reviewed'?'Đã kiểm tra':'Báo nhầm'}</span>`}</div></div></article>`).join('')||'<p class="empty-home">Chưa có cảnh báo. Hãy thử tạo sự kiện mô phỏng.</p>';}if(loadRule){const r=data.rule;$('#home-rule-controls').disabled=false;$('#rule-motion').checked=r.motionEnabled;$('#rule-person').checked=r.personEnabled;$('#rule-unknown').checked=r.unknownEnabled;$('#rule-departure').checked=r.departureEnabled;$('#rule-offline').checked=r.offlineEnabled;$('#rule-start').value=r.startHour;$('#rule-end').value=r.endHour;$('#rule-seconds').value=r.minimumSeconds;}}catch(err){if(sequence!==homeRequestSequence)return;showHomeFreshness(true);}}
let incidentCursor = null, incidentRequest = 0, incidentSince = null;
async function loadIncidents(append = false) {
  const sequence=++incidentRequest, button=$('#incident-more'), message=$('#incident-message');
  button.disabled=true; message.textContent='Đang tải nhật ký…';
  const params=new URLSearchParams();
  if ($('#incident-camera').value) params.set('camera',$('#incident-camera').value);
  if ($('#incident-type').value) params.set('type',$('#incident-type').value);
  if (!append) {
    incidentCursor = null;
    button.hidden = true;
    $('#home-events').textContent = '';
    const hours = Number($('#incident-period')?.value || 0);
    incidentSince = hours ? new Date(Date.now() - hours * 3600000).toISOString() : null;
  }
  if (incidentSince) params.set('since', incidentSince);
  if (append && incidentCursor) {params.set('beforeAt',incidentCursor.at);params.set('beforeId',incidentCursor.id);}
  try {
    const page=await api('/api/home/incidents?'+params);
    if(sequence!==incidentRequest)return;
    if (incidentSince && Date.parse(page.since) !== Date.parse(incidentSince)) {
      message.textContent = 'Máy chủ chưa hỗ trợ lọc thời gian. Chọn Tất cả thời gian để xem nhật ký.';
      return;
    }
    const rows=page.items.map(e=>`<div class="event-row"><span class="event-dot"></span><div><strong>${esc(homeTypes[e.type]||e.type)}</strong><p>${esc(e.zone)} · ${esc(e.camera)}${e.plate?' · '+esc(e.plate):''}</p></div><time>${new Date(e.occurredAt).toLocaleString('vi-VN',{timeZone:'Asia/Ho_Chi_Minh'})}</time></div>`).join('');
    if(append) $('#home-events').insertAdjacentHTML('beforeend',rows); else $('#home-events').innerHTML=rows||'<p class="empty-home">Không có sự kiện phù hợp.</p>';
    incidentCursor=page.nextAt&&page.nextId?{at:page.nextAt,id:page.nextId}:null;
    button.hidden=!incidentCursor;message.textContent='';
  } catch {if(sequence===incidentRequest)message.textContent=authSuspended&&!sessionStorage.getItem('homesentinel-auth')?'Đăng nhập để xem nhật ký.':'Không tải được nhật ký. Hãy kiểm tra kết nối và thử lại.';}
  finally {if(sequence===incidentRequest)button.disabled=false;}
}
for(const selector of ['#incident-camera','#incident-type','#incident-period']) $(selector)?.addEventListener('change',()=>loadIncidents());
$('#incident-more').onclick=()=>loadIncidents(true);
$('#home-reload').onclick=()=>(refreshHome(true),loadIncidents());
$('#home-notifications').onclick=async()=>{const msg=$('#home-sim-message');if(!('Notification' in window)){msg.textContent='Trình duyệt không hỗ trợ thông báo.';return;}try{const permission=await Notification.requestPermission();notificationsEnabled=permission==='granted';msg.className=notificationsEnabled?'status-message success':'status-message';msg.textContent=notificationsEnabled?'Đã bật thông báo khi trang này đang hiển thị.':'Bạn chưa cho phép thông báo.';if(notificationsEnabled)$('#home-notifications').textContent='Thông báo đã bật';}catch{msg.textContent='Không thể bật thông báo trên trình duyệt này.';}};
$('#home-rule-form').onsubmit=async e=>{e.preventDefault();const msg=$('#home-rule-message');try{await api('/api/home/rule',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({motionEnabled:$('#rule-motion').checked,personEnabled:$('#rule-person').checked,unknownEnabled:$('#rule-unknown').checked,departureEnabled:$('#rule-departure').checked,offlineEnabled:$('#rule-offline').checked,startHour:Number($('#rule-start').value),endHour:Number($('#rule-end').value),minimumSeconds:Number($('#rule-seconds').value)})});msg.className='status-message success';msg.textContent='Đã lưu quy tắc.';await refreshHome();}catch(err){msg.className='status-message';msg.textContent=err.message;}};
let gatewayState=null;
async function refreshGateway(){try{const state=await api('/api/gateway/status');gatewayState=state;$('#gateway-broker').textContent=state.paused?'Đang tạm ngắt':state.brokerState==='online'?'Đã kết nối':state.brokerState==='offline'?'Mất kết nối':'Đang kiểm tra';$('#gateway-pending').textContent=state.pending;$('#gateway-published').textContent=state.published;$('#gateway-last').textContent=state.lastPublished?new Date(state.lastPublished).toLocaleString('vi-VN',{timeZone:'Asia/Ho_Chi_Minh'}):'Chưa có';$('#gateway-toggle').disabled=false;$('#gateway-toggle').textContent=state.paused?'Kết nối lại Kafka':'Mô phỏng mất kết nối';$('#gateway-note').textContent=state.paused?'Đã tạm dừng gửi event. Event mới vẫn được lưu tại gateway.':state.lastError||'Đã gửi tới Kafka không có nghĩa là worker đã xử lý xong.';}catch(err){gatewayState=null;$('#gateway-broker').textContent=authSuspended&&!sessionStorage.getItem('homesentinel-auth')?'Cần đăng nhập':'Gateway không phản hồi';$('#gateway-toggle').textContent=authSuspended?'Đăng nhập để tiếp tục':'Không khả dụng';for(const key of ['pending','published','last'])$('#gateway-'+key).textContent='—';$('#gateway-toggle').disabled=true;$('#gateway-note').textContent=err.message;}}
$('#gateway-toggle').onclick=async()=>{if(!gatewayState)return;const button=$('#gateway-toggle');button.disabled=true;try{await api('/api/gateway/connection',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({paused:!gatewayState.paused})});await refreshGateway();}catch(err){$('#gateway-note').textContent=err.message;button.disabled=false;}};
$('#home-sim-form').onsubmit=async e=>{e.preventDefault();const msg=$('#home-sim-message');const button=e.target.querySelector('button[type=submit]');button.disabled=true;msg.textContent='Đang lưu sự kiện tại gateway…';try{let occurredAt=new Date();if($('#home-time').value==='night'){const vietnam=new Date(Date.now()+7*3600000);occurredAt=new Date(Date.UTC(vietnam.getUTCFullYear(),vietnam.getUTCMonth(),vietnam.getUTCDate(),1-7));}const event={eventId:crypto.randomUUID(),cameraId:$('#home-camera').value,type:$('#home-type').value,occurredAt:occurredAt.toISOString(),durationSeconds:Number($('#home-duration').value),plate:$('#home-plate').value.trim()||null};await post('/api/gateway/events',event);trackJourney(event.eventId,event.type);msg.className='status-message success';msg.textContent='Đã lưu trên gateway. Event sẽ xuất hiện trong nhật ký sau khi worker xử lý.';await refreshGateway();setTimeout(()=>loadIncidents(),1500);}catch(err){msg.className='status-message';msg.textContent=err.message;}finally{button.disabled=false;}};
document.addEventListener('click',async e=>{const button=e.target.closest('[data-home-review]');if(!button)return;button.disabled=true;$('#home-alert-message').textContent='';try{await post('/api/home/alerts/'+encodeURIComponent(button.dataset.homeReview)+'/review',{status:button.dataset.status});await refreshHome();}catch(err){$('#home-alert-message').textContent=err.message;}finally{if(button.isConnected)button.disabled=false;}});
let polling = false;
async function pollHome() {
  if (polling || document.hidden || $('#view-home').hidden) return;
  polling = true;
  try {
    await Promise.allSettled([refreshHome(), refreshGateway(), refreshJourney()]);
  } finally {
    polling = false;
  }
}
refreshGateway();
setInterval(pollHome, 5000);
document.addEventListener('visibilitychange', pollHome);
refreshHome(true);
loadIncidents();
$('#today').textContent=new Date().toLocaleDateString('vi-VN',{day:'numeric',month:'long',year:'numeric'});if('serviceWorker' in navigator)navigator.serviceWorker.register('/sw.js').catch(()=>{});

// The cached shell is available offline; live data and actions still require the server.
function updateConnectivity() { const status = $('#connection-status'); status.hidden = navigator.onLine; status.textContent = navigator.onLine ? '' : 'Bạn đang ngoại tuyến. Dữ liệu trực tiếp và thao tác cần kết nối; gateway vẫn lưu sự kiện khi có thể truy cập gateway cục bộ.'; }
window.addEventListener('online', () => { updateConnectivity(); pollHome(); });
window.addEventListener('offline', () => { ++homeRequestSequence; updateConnectivity(); showHomeFreshness(true); });
updateConnectivity();
let installPrompt;
window.addEventListener('beforeinstallprompt', event => { event.preventDefault(); installPrompt = event; $('#install-app').hidden = false; });
$('#install-app').addEventListener('click', async () => { if (!installPrompt) return; const prompt = installPrompt; installPrompt = null; $('#install-app').hidden = true; await prompt.prompt(); });
window.addEventListener('appinstalled', () => { installPrompt = null; $('#install-app').hidden = true; });

// Follow one locally saved event without treating broker acknowledgement as processing.
let journeyId = null, journeyType = null, journeyRequestSequence=0, retryingEnrichment=false;
try { journeyId = sessionStorage.getItem('homesentinel-journey-id'); journeyType = sessionStorage.getItem('homesentinel-journey-type'); } catch {}
function trackJourney(id,type=null) {
  journeyId = id; journeyType = type;
  $('#journey-enrichment').textContent='';$('#retry-enrichment').hidden=true;$('#retry-enrichment-message').textContent='';
  try { sessionStorage.setItem('homesentinel-journey-id', id); if(type)sessionStorage.setItem('homesentinel-journey-type',type);else sessionStorage.removeItem('homesentinel-journey-type'); } catch {}
  refreshJourney();
}
async function refreshJourney() {
  const id = journeyId;
  if (!id) return;
  const sequence=++journeyRequestSequence;
  const card = $('#event-journey'); card.hidden = false;
  $('#journey-id').textContent = 'Mã sự kiện · ' + id;
  const enrichment=$('#journey-enrichment'); enrichment.hidden=journeyType!=='vehicle_detected_synthetic';
  if(enrichment.hidden)$('#retry-enrichment').hidden=true;
  if(!enrichment.hidden && !enrichment.textContent)enrichment.textContent='Đang chờ dữ liệu xe giả lập…';
  try {
    const [gatewayResponse, processedResponse] = await Promise.all([
      fetch('/api/gateway/events/' + encodeURIComponent(id),{headers:authHeaders()}),
      fetch('/api/events/' + encodeURIComponent(id),{headers:authHeaders()})
    ]);
    if (id !== journeyId || sequence !== journeyRequestSequence) return;
    if (!gatewayResponse.ok) throw new Error('Không thể xác nhận trạng thái trên gateway.');
    const gateway = await gatewayResponse.json();
    if (!processedResponse.ok && processedResponse.status !== 404) throw new Error('Không thể xác nhận trạng thái xử lý.');
    const result = processedResponse.ok ? await processedResponse.json() : null;
    if (id !== journeyId || sequence !== journeyRequestSequence) return;
    const processed = result?.status === 'processed';
    const rejected = result?.status === 'rejected';
    const published = gateway.state === 'published' || processed || rejected;
    $('#journey-local').classList.add('done');
    $('#journey-broker').classList.toggle('done', published);
    $('#journey-worker').classList.toggle('done', processed);
    $('#journey-state').textContent = processed ? 'Đã xử lý' : rejected ? 'Cần kiểm tra' : published ? 'Đang chờ worker' : 'Đang chờ đồng bộ';
    $('#journey-detail').textContent = processed ? 'Worker đã ghi nhận sự kiện vào cơ sở dữ liệu.' : rejected ? 'Worker từ chối: ' + (result.error || 'Không rõ nguyên nhân.') : published ? 'Kafka đã nhận. Event có thể chưa được xử lý.' : 'Event đã lưu tại gateway và sẽ được thử gửi lại.';
    if(journeyType==='vehicle_detected_synthetic' && processed){
      try {
        const vehicleResponse=await fetch('/api/vehicles/events/'+encodeURIComponent(id),{headers:authHeaders()});
        if(id!==journeyId || sequence!==journeyRequestSequence)return;
        if(vehicleResponse.status===404){enrichment.textContent='Đang chờ dữ liệu xe giả lập…';$('#retry-enrichment').hidden=true;}
        else if(!vehicleResponse.ok)throw new Error('unavailable');
        else {const vehicle=await vehicleResponse.json();if(id!==journeyId || sequence!==journeyRequestSequence)return;$('#retry-enrichment').hidden=vehicle.status!=='failed' || !['owner','member'].includes(currentRole) || retryingEnrichment;enrichment.textContent=vehicle.status==='completed' ? 'Kết quả giả lập: '+(vehicle.vehicleClass==='simulated-car'?'ô tô':vehicle.vehicleClass==='simulated-truck'?'xe tải':'không xác định')+' · không phải nhận diện AI.' : vehicle.status==='failed' ? 'Không thể xử lý dữ liệu xe giả lập sau nhiều lần thử.' : 'Đang xử lý dữ liệu xe giả lập…';}
      }catch{if(id===journeyId && sequence===journeyRequestSequence){enrichment.textContent='Chưa thể tải kết quả xe giả lập.';$('#retry-enrichment').hidden=true;}}
    }
  } catch {
    if (id !== journeyId || sequence !== journeyRequestSequence) return;
    for (const step of ['local','broker','worker']) $('#journey-' + step).classList.remove('done');
    $('#journey-state').textContent = 'Chưa xác nhận';
    $('#journey-detail').textContent = 'Không thể tải trạng thái hiện tại. Thử lại khi kết nối ổn định.';
    $('#retry-enrichment').hidden=true;
  }
}
$('#retry-enrichment').addEventListener('click',async()=>{
  const id=journeyId;if(!id || retryingEnrichment)return;
  retryingEnrichment=true;++journeyRequestSequence;const button=$('#retry-enrichment'),message=$('#retry-enrichment-message');button.disabled=true;message.textContent='Đang gửi yêu cầu thử lại…';
  try{await post('/api/vehicles/events/'+encodeURIComponent(id)+'/retry',{});if(id===journeyId){button.hidden=true;message.className='status-message success';message.textContent='Đã đưa vào hàng đợi xử lý lại.';}}
  catch(err){if(id===journeyId){message.className='status-message';message.textContent=err.message;}}
  finally{retryingEnrichment=false;button.disabled=false;if(id===journeyId)refreshJourney();}
});
if (journeyId) refreshJourney();

// Video stays in the browser. A simple frame difference detects motion, not people or vehicles.
let phoneStream=null, phoneTimer=null, previousFrame=null, lastMotion=0, lastHeartbeat=0, sendingMotion=false;
let scheduleEnabled=false, scheduleTimer=null, cameraStarting=false, cameraGeneration=0;
function stopPhoneCamera(reason='Camera đã dừng.') {
  cameraGeneration++;
  if(phoneTimer) clearInterval(phoneTimer);phoneTimer=null;
  phoneStream?.getTracks().forEach(track=>track.stop());phoneStream=null;previousFrame=null;
  const video=$('#phone-video');video.srcObject=null;video.hidden=true;$('#phone-placeholder').hidden=false;
  $('#phone-start').hidden=false;$('#phone-stop').hidden=true;$('#phone-status').textContent=reason;
}
async function startPhoneCamera(scheduleProbe=false){
  if(cameraStarting || phoneStream)return false;
  window.disarmGuard?.();
  cameraStarting=true;const generation=cameraGeneration;
  const button=$('#phone-start');button.disabled=true;
  try {
    if(!navigator.mediaDevices?.getUserMedia) throw new Error('Cần HTTPS hoặc localhost và trình duyệt hỗ trợ camera.');
    const stream=await navigator.mediaDevices.getUserMedia({video:{facingMode:{ideal:'environment'}},audio:false});
    if(generation!==cameraGeneration || document.hidden || $('#view-home').hidden){stream.getTracks().forEach(track=>track.stop());return false;}
    phoneStream=stream;
    if(scheduleProbe && !withinPhoneSchedule()){stopPhoneCamera('Lịch đã bật; camera sẽ mở trong khung giờ đã chọn khi trang hiển thị.');return true;}
    const video=$('#phone-video');video.srcObject=phoneStream;video.hidden=false;$('#phone-placeholder').hidden=true;await video.play();
    if(generation!==cameraGeneration || !phoneStream)return false;
    button.hidden=true;$('#phone-stop').hidden=false;lastHeartbeat=0;lastMotion=0;$('#phone-status').textContent='Đang quan sát. Chuyển động được gửi tối đa một lần mỗi 30 giây.';
    const canvas=document.createElement('canvas');canvas.width=64;canvas.height=48;const ctx=canvas.getContext('2d',{willReadFrequently:true});
    phoneStream.getVideoTracks()[0].addEventListener('ended',()=>stopPhoneCamera('Camera đã ngừng. Hãy bật lại nếu muốn tiếp tục.'));
    phoneTimer=setInterval(async()=>{
      if(!phoneStream || video.readyState<2 || sendingMotion)return;
      ctx.drawImage(video,0,0,64,48);const pixels=ctx.getImageData(0,0,64,48).data;const gray=new Uint8Array(64*48);let changed=0;
      for(let i=0;i<gray.length;i++){let j=i*4;gray[i]=(pixels[j]+pixels[j+1]+pixels[j+2])/3;if(previousFrame && Math.abs(gray[i]-previousFrame[i])>30)changed++;}
      const motion=previousFrame && changed/gray.length>.15;previousFrame=gray;
      const now=Date.now();const sendMotion=motion && now-lastMotion>=30000;const sendHeartbeat=now-lastHeartbeat>=60000;if(!sendMotion && !sendHeartbeat)return;
      if(sendMotion)lastMotion=now;lastHeartbeat=now;sendingMotion=true;
      const event={eventId:crypto.randomUUID(),cameraId:$('#phone-zone').value,type:sendMotion?'motion_detected':'heartbeat',occurredAt:new Date().toISOString(),durationSeconds:0,plate:null};
      try{await post('/api/gateway/events',event);if(sendMotion){trackJourney(event.eventId);$('#phone-status').textContent='Đã lưu sự kiện chuyển động tại gateway; chờ xử lý.';}await refreshGateway();setTimeout(()=>{refreshHome();if(sendMotion)loadIncidents();},2000);}
      catch{$('#phone-status').textContent='Không gửi được sự kiện. Kiểm tra kết nối; video không được lưu.';}finally{sendingMotion=false;}
    },1000);
    return true;
  }catch(error){stopPhoneCamera(error.message||'Không thể mở camera. Kiểm tra quyền truy cập.');return false;}finally{button.disabled=false;cameraStarting=false;}
}
$('#phone-start').onclick=()=>startPhoneCamera();
function withinPhoneSchedule() {
  const start=$('#phone-schedule-start').value, end=$('#phone-schedule-end').value;
  if(!start || !end || start===end)return false;
  const now=new Date(), current=now.getHours()*60+now.getMinutes();
  const minutes=value=>Number(value.slice(0,2))*60+Number(value.slice(3,5));
  const a=minutes(start), b=minutes(end);
  return a<b ? current>=a && current<b : current>=a || current<b;
}
function disablePhoneSchedule() {
  scheduleEnabled=false;clearInterval(scheduleTimer);scheduleTimer=null;
  $('#phone-schedule-enable').hidden=false;$('#phone-schedule-disable').hidden=true;
}
async function checkPhoneSchedule() {
  if(!scheduleEnabled)return;
  if(document.hidden || $('#view-home').hidden){if(phoneStream)stopPhoneCamera('Camera đã dừng vì trang không hiển thị.');return;}
  if(!withinPhoneSchedule()){if(phoneStream || cameraStarting)stopPhoneCamera('Ngoài khung giờ: camera đã tắt.');return;}
  if(!phoneStream && !cameraStarting){
    if(!await startPhoneCamera()){disablePhoneSchedule();$('#phone-status').textContent+=' Lịch đã tắt; hãy kiểm tra quyền camera và bật lại.';}
  }
}
$('#phone-schedule-enable').onclick=async()=>{
  const start=$('#phone-schedule-start').value,end=$('#phone-schedule-end').value;
  if(!start || !end || start===end){$('#phone-status').textContent='Chọn giờ bắt đầu và kết thúc khác nhau.';return;}
  if(document.hidden || $('#view-home').hidden)return;
  const button=$('#phone-schedule-enable');button.disabled=true;
  const ok=phoneStream ? true : await startPhoneCamera(true);button.disabled=false;
  if(!ok)return;
  scheduleEnabled=true;button.hidden=true;$('#phone-schedule-disable').hidden=false;
  scheduleTimer=setInterval(checkPhoneSchedule,10000);await checkPhoneSchedule();
};
$('#phone-schedule-disable').onclick=()=>{disablePhoneSchedule();stopPhoneCamera('Đã tắt lịch và camera.');};
for(const id of ['#phone-schedule-start','#phone-schedule-end'])$(id).addEventListener('change',()=>{
  if(scheduleEnabled && (!$('#phone-schedule-start').value || !$('#phone-schedule-end').value || $('#phone-schedule-start').value===$('#phone-schedule-end').value)){disablePhoneSchedule();stopPhoneCamera('Giờ không hợp lệ; lịch đã tắt.');return;}
  checkPhoneSchedule();
});
$('#phone-stop').onclick=()=>{disablePhoneSchedule();stopPhoneCamera();};
$('#phone-demo').addEventListener('toggle',event=>{
  if(!event.currentTarget.open && (phoneStream || cameraStarting || scheduleEnabled)) {
    disablePhoneSchedule();stopPhoneCamera('Đã dừng khi đóng chế độ ghi sự kiện demo.');
  }
});
$('#demo-tools').addEventListener('toggle',event=>{
  if(!event.target.open)$('#phone-demo').open=false;
});
document.addEventListener('visibilitychange',()=>{if(document.hidden && (phoneStream || cameraStarting))stopPhoneCamera('Camera đã dừng vì trang không còn hiển thị.');else if(!document.hidden)checkPhoneSchedule();});
document.querySelectorAll('.nav').forEach(button=>button.addEventListener('click',()=>{if(button.dataset.view!=='home' && (phoneStream || cameraStarting))stopPhoneCamera('Camera đã dừng khi rời màn hình giám sát.');else if(button.dataset.view==='home')checkPhoneSchedule();}));

$('#phone-zone').addEventListener('change',()=>{previousFrame=null;lastHeartbeat=0;});
