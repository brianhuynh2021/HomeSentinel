const $ = s => document.querySelector(s);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
function authHeaders(headers={}) { const token=sessionStorage.getItem('homesentinel-auth'); return {...headers,...(token?{Authorization:'Bearer '+token}:{})}; }
let currentRole=null;
function rememberIdentity(user){document.body?.classList.remove('guest');currentRole=user.role;try{sessionStorage.setItem('homesentinel-user',JSON.stringify(user));}catch{}const name=$('#account-name'),role=$('#account-role');if(name)name.textContent=user.username||'HomeSentinel';if(role)role.textContent=({owner:'Chủ nhà',member:'Thành viên',viewer:'Chỉ xem'})[user.role]||'Tài khoản';$('#account-action').textContent='Đăng xuất';}
try{const saved=JSON.parse(sessionStorage.getItem('homesentinel-user')||'null');if(saved && sessionStorage.getItem('homesentinel-auth'))rememberIdentity(saved);}catch{}
let stopSensorOnAuth=null, closeLinkOnAuth=null;
let phoneStream=null, phoneTimer=null;
let scheduleEnabled=false, scheduleTimer=null, cameraStarting=false, cameraGeneration=0;
let loginPromise=null, authSuspended=sessionStorage.getItem('homesentinel-auth-paused')==='1';
function setPasswordVisible(visible) {
  $('#login-password').type=visible?'text':'password';
  $('#toggle-password').ariaPressed=String(visible);
}
$('#toggle-password').addEventListener('click',()=>setPasswordVisible($('#login-password').type==='password'));
function loginUser(force=false) {
  globalThis.proofs?.reset();
  if(force){authSuspended=false;sessionStorage.removeItem('homesentinel-auth-paused');}
  if(authSuspended)return Promise.reject(new Error('Hãy đăng nhập để xem dữ liệu.'));
  if(loginPromise)return loginPromise;
  stopSensorOnAuth?.();
  closeLinkOnAuth?.();
  // A replacement session may belong to a different household.
  if (sessionStorage.getItem('homesentinel-auth') &&
      (phoneStream || cameraStarting || scheduleEnabled)) {
    disablePhoneSchedule();
    stopPhoneCamera('Phiên đăng nhập đã hết. Đăng nhập và bật lại camera để tiếp tục.');
  }
  const dialog=$('#login-dialog'), form=$('#login-form'), error=$('#login-error'), submit=$('#login-submit');
  const localDemo=['localhost','127.0.0.1','[::1]'].includes(location.hostname);
  setPasswordVisible(false);
  $('#login-username').value=localDemo?'demo':'';$('#login-password').value=localDemo?'local-demo-change-me':'';$('#login-tenant').value='';error.hidden=true;submit.disabled=false;
  loginPromise=new Promise((resolve,reject)=>{
    let busy=false;
    const cleanup=()=>{form.removeEventListener('submit',onSubmit);dialog.removeEventListener('cancel',onCancel);$('#login-cancel').removeEventListener('click',onCancel);$('#login-password').value='';setPasswordVisible(false);if(dialog.open)dialog.close();};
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
  if(window.emailGuardActive?.())await window.disarmGuard();
  if(sessionStorage.getItem('homesentinel-auth')){await window.homePush?.logout();sessionStorage.removeItem('homesentinel-auth');sessionStorage.removeItem('homesentinel-user');sessionStorage.removeItem('homesentinel-journey-id');sessionStorage.removeItem('homesentinel-journey-type');sessionStorage.setItem('homesentinel-auth-paused','1');location.reload();return;}
  try{await loginUser(true);refreshHome(true);if($('#demo-tools').open)refreshGateway();loadIncidents();refreshGuardSettings();}catch{}
});
async function api(path, options={}) {
  const usedToken=sessionStorage.getItem('homesentinel-auth');
  const send=()=>fetch(path,{...options,headers:authHeaders(options.headers||{})});
  let response=await send();
  if(response.status===401){
    if(globalThis.emailGuardActive?.())throw new Error('Phiên tài khoản đã hết. Canh qua email vẫn chạy. Dừng canh để đăng nhập lại.');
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
const homeTypes={
  vehicle_missing:'Mất dấu xe',vehicle_shifted:'Xe đổi vị trí',vehicle_exited:'Xe ra ngoài vùng canh',
  asset_motion:'Vùng tài sản',camera_lost:'Mất webcam',camera_obstructed:'Hình tối đen',camera_moved:'Máy bị nghiêng',person_seen:'Có người',
  door_vibration:'Cửa rung nhiều lần',
  vehicle_movement:'Cảm biến trên xe dịch chuyển',
  person_lingering:'Có người trong khung hình lâu',
  person_near_vehicle:'Người gần xe',unknown_vehicle:'Xe chưa nhận diện',vehicle_departed:'Xe rời khu vực',motion_detected:'Chuyển động',vehicle_detected_synthetic:'Phát hiện xe giả lập',heartbeat:'Heartbeat'};
let homeSnapshot; let knownHomeAlertIds=null; let notificationsEnabled=false;
try{notificationsEnabled=sessionStorage.getItem('homesentinel-notify')==='1' && typeof Notification!=='undefined' && Notification.permission==='granted';}catch{}
const receiverZones={'Sân trước':'front','Cổng và trước nhà':'gate','Sau nhà':'back'};
let lastHomeUpdate = null; let homeRequestSequence = 0;
let cameraRenderKey=null, alertRenderKey=null;
// Use one tenant-scoped snapshot, independent of the user's history filters.
function motionZones(snapshot, now=Date.now()) {
  if (!snapshot.rule.motionEnabled) return [];
  const recent = (snapshot.incidents || []).filter(event => {
    const age = now - Date.parse(event.occurredAt);
    return (event.type === 'motion_detected'||event.type==='asset_motion') && event.zone && age >= 0 && age <= 120000;
  });
  recent.sort((a,b) => Date.parse(a.occurredAt) - Date.parse(b.occurredAt));
  const zones = [...new Set(recent.map(event => event.zone))];
  return zones.length >= 2 ? zones : [];
}

// Correlate only enabled signals from this household's latest snapshot.
function signalWarning(snapshot, now=Date.now()) {
  const byZone = new Map();
  const enabled = new Set();
  if (snapshot.rule.sensorEnabled) {
    enabled.add('door_vibration');
    enabled.add('vehicle_movement');
  }
  if (snapshot.rule.lingeringEnabled) enabled.add('person_lingering');
  if (snapshot.rule.motionEnabled) {enabled.add('motion_detected');enabled.add('asset_motion');}
  for (const item of snapshot.incidents || []) {
    if (!item.zone || !enabled.has(item.type)) continue;
    const age = now - Date.parse(item.occurredAt);
    if (!(age >= 0 && age <= 120000)) continue;
    if (!byZone.has(item.zone)) byZone.set(item.zone,new Set());
    byZone.get(item.zone).add(item.type);
  }
  const urgent = [], ordinary = [];
  for (const [zone, signals] of byZone) {
    const physical = signals.has('door_vibration') || signals.has('vehicle_movement');
    const camera = signals.has('person_lingering') || signals.has('motion_detected') || signals.has('asset_motion');
    if (!physical && !signals.has('person_lingering')) continue;
    const target = physical && camera ? urgent : ordinary;
    target.push(zone + ' — ' + [...signals].sort().map(type=>homeTypes[type]).join(', '));
  }
  const zones = motionZones(snapshot,now);
  if (zones.length) ordinary.push('Chuyển động tại ' + zones.join(', '));
  const high = urgent.length > 0;
  const detail = [...urgent,...ordinary].join(' · ');
  const label = high ? 'Ưu tiên kiểm tra' : 'Cần kiểm tra';
  return {high, multi:zones.length>0, message:detail ? label + ' · ' + detail + ' (2 phút qua)' : ''};
}

function phoneLink(address, zone, mode='phone') {
  let url;
  try { url = new URL(address); } catch { return null; }
  if (url.protocol !== 'https:' || url.username || url.password ||
      ['localhost','127.0.0.1','[::1]'].includes(url.hostname) ||
      !['phone','person','door','vehicle'].includes(mode) || !['front','gate','back'].includes(zone)) return null;
  return url.origin + '/#' + mode + '-' + zone;
}

let wasMultiZone = false;
function updateMotionWarning(snapshot) {
  const warning = $('#motion-warning');
  const {high, multi, message} = snapshot ? signalWarning(snapshot) : {high:false,multi:false,message:''};
  if (warning.textContent === message) return;
  const escalating = high && warning.dataset.priority !== 'high';
  warning.dataset.priority = high ? 'high' : 'normal';
  warning.hidden = !message;
  warning.textContent = message;
  if (escalating) notifyHome('Camera và cảm biến cùng ghi nhận tác động', message);
  else if (multi && !wasMultiZone) notifyHome('Chuyển động ở nhiều khu vực', message);
  wasMultiZone = multi;
}

function notifyHome(title, body, tag) {
  if (!notificationsEnabled || typeof Notification==='undefined' || Notification.permission !== 'granted') return;
  try {
    const note=new Notification('HomeSentinel · ' + title, {body, tag: tag || 'hs-home'});
    note.onclick=()=>{window.focus(); if(location.hash!=='#nhan')location.hash='#nhan';};
  }
  catch {
    notificationsEnabled=false;
    try{sessionStorage.removeItem('homesentinel-notify');}catch{}
    $('#home-notifications').textContent='Bật thông báo';
    const receiverButton=$('#receiver-notify'); if(receiverButton)receiverButton.textContent='Bật thông báo trên máy này';
    $('#notification-status').textContent='Không thể hiện thông báo hệ thống. Hãy theo dõi tin trên trang Người nhận.';
  }
}

let lastReadiness=null;
function showReadiness({cameras,insights=[],quickHealth={}}) {
  const panel=$('#night-readiness');
  const health=quickHealth||{};
  panel.hidden=!Object.keys(health).length && !insights.length;
  const owner=sessionStorage.getItem('homesentinel-auth');
  const previous=owner && lastReadiness?.owner===owner?lastReadiness.health:null;
  if(previous&&quickHealth){
    for(const camera of cameras){
      const id=camera.id;
      if(previous[id]&&!health[id])notifyHome('Mất tín hiệu camera nhanh',camera.zone+' · Kiểm tra máy hoặc kết nối.');
      if(previous[id+'-sensor']&&!health[id+'-sensor'])notifyHome('Mất tín hiệu cảm biến nhanh',camera.zone+' · Kiểm tra máy hoặc kết nối.');
      if(health[id]!==previous[id]&&health[id]==='obstructed')notifyHome('Hình ảnh chuyển sang tối đen',camera.zone+' · Kiểm tra ánh sáng và ống kính.');
      if(health[id]!==previous[id]&&health[id]==='low_battery')notifyHome('Camera nhanh báo pin yếu',camera.zone);
    }
  }
  lastReadiness=quickHealth?{owner,health}:null;
  const ready=cameras.filter(c=>health[c.id]==='normal');
  const hints={waiting:'đang chờ · camera đã tắt',low_battery:'pin yếu',obstructed:'kiểm tra ống kính',dark:'thiếu sáng',bright:'quá sáng'};
  $('#readiness-title').textContent=Object.keys(health).length?'Camera nhanh · '+ready.length+'/'+cameras.filter(c=>health[c.id]).length+' camera báo đủ sáng':'Kiểm tra trước khi canh đêm';
  const issues=cameras.filter(c=>health[c.id] && health[c.id]!=='normal').map(c=>c.zone+' · '+(hints[health[c.id]]||'chưa có dữ liệu'));
  const sensors=cameras.filter(c=>health[c.id+'-sensor']==='ready').map(c=>c.zone);
  $('#readiness-help').textContent=!Object.keys(health).length?'Chưa có dữ liệu từ máy ghép nhanh. Thử ánh sáng và đi ngang vùng canh trước khi đặt máy.':(issues.join('  /  ')||'Thử đi qua từng vùng để kiểm tra khả năng phát hiện.')+
    (sensors.length?' · Cảm biến vừa kết nối ở '+sensors.join(', '):'');
  $('#signal-story').innerHTML=(insights||[]).map(item=>{
    const sequence=item.sequence.map(step=>new Date(step.at).toLocaleTimeString('vi-VN')+' '+homeTypes[step.type]).join(' → ');
    return '<div><strong>'+esc(item.zone)+(item.priority?' · Ưu tiên kiểm tra':'')+'</strong><p>'+esc(sequence)+'</p>'+(item.advice?'<small>'+esc(item.advice)+'</small>':'')+'</div>';
  }).join('');
}
function showLiveWarnings(items=[]) {
  const node=$('#live-warnings');
  if(!node)return;
  node.hidden=!items?.length;
  const html=(items||[]).map(({zone,warning:w})=>{
    const labels=['Theo dõi','Cần kiểm tra','Ưu tiên','Khẩn'];
    const steps=w.steps.slice(-5).map(s=>'<li><time>'+new Date(s.at).toLocaleTimeString('vi-VN')+'</time> '+esc(homeTypes[s.type]||s.type)+'</li>').join('');
    return '<article data-level="'+Number(w.level)+'"><div><span>'+labels[w.level]+'</span><strong>'+esc(zone)+' · '+esc(w.title)+'</strong></div><ol>'+steps+'</ol></article>';
  }).join('');
  if(node.innerHTML!==html)node.innerHTML=html;
}
function showHomeFreshness(stale) {
  if(stale)showLiveWarnings();
  if (stale) {lastReadiness=null;updateMotionWarning(null);$('#night-readiness').hidden=true;}
  const el = $('#home-freshness');
  el.classList.toggle('stale', stale);
  const last = lastHomeUpdate ? ' Lần cập nhật gần nhất: ' + lastHomeUpdate.toLocaleTimeString('vi-VN') + '.' : '';
  el.textContent = stale ? (authSuspended && !sessionStorage.getItem('homesentinel-auth') ? 'Đăng nhập để xem trạng thái camera.' : 'Chưa cập nhật được trạng thái camera; thông tin có thể đã cũ.' + last) : 'Đã cập nhật trạng thái camera lúc ' + lastHomeUpdate.toLocaleTimeString('vi-VN') + '.';
}
async function refreshHome(updateRule = false) {
  const sequence = ++homeRequestSequence;
  try {
    const data = await api('/api/home');
    if (sequence !== homeRequestSequence) return;
    const loadRule = updateRule || !homeSnapshot;
    lastHomeUpdate = new Date();
    showHomeFreshness(false);
    homeSnapshot = data;
    showLiveWarnings(data.liveWarnings);
    window.homePush?.load();
    globalThis.proofs?.sync();
    updateMotionWarning(data);
    showReadiness(data);
    const openAlerts = data.alerts.filter((a) => a.status === 'open');
    if (knownHomeAlertIds)
      for (const alert of openAlerts)
        if (!knownHomeAlertIds.has(alert.id)) notifyHome(alert.title, alert.zone + ' · ' + alert.detail, 'hs-alert-'+alert.id);
    knownHomeAlertIds = new Set(data.alerts.map((a) => a.id));
    $('#home-alert-count').textContent = openAlerts.length;
    $('#home-alert-count').hidden = !openAlerts.length;
    const cameraKey = JSON.stringify(data.cameras);
    if (cameraKey !== cameraRenderKey) {
      cameraRenderKey = cameraKey;
      $('#home-cameras').innerHTML = data.cameras
        .map(
          (c) =>
            `<div class="card camera-card"><svg class="icon camera-icon" aria-hidden="true"><use href="#i-camera"/></svg><div><strong>${esc(c.zone)}</strong><small class="${c.online ? 'online' : 'offline'}">${c.online ? 'Có tín hiệu gần đây' : 'Chưa có tín hiệu gần đây'}</small></div></div>`,
        )
        .join('');
    }
    const alertKey = JSON.stringify(data.alerts);
    if (alertKey !== alertRenderKey) {
      alertRenderKey = alertKey;
      $('#home-alerts').innerHTML =
        data.alerts
          .map(
            (a) =>
              `<article class="home-alert"><div class="alert-symbol">!</div><div class="home-alert-body"><strong>${esc(a.title)}</strong><p>${esc(a.detail)}</p><small>${esc(a.zone)} · ${new Date(a.createdAt).toLocaleString('vi-VN', { timeZone: 'Asia/Ho_Chi_Minh' })}</small><div class="home-actions">${a.status === 'open' ? `<button class="row-button" data-home-review="${esc(a.id)}" data-status="reviewed">Đã kiểm tra</button> <button class="row-button" data-home-review="${esc(a.id)}" data-status="normal">Bình thường</button> <button class="row-button" data-home-review="${esc(a.id)}" data-status="suspicious">Đáng ngờ</button> <button class="row-button" data-home-review="${esc(a.id)}" data-status="false_alarm">Báo nhầm</button>` : `<span class="tag">${a.status==='normal'?'Bình thường':a.status==='suspicious'?'Đáng ngờ':a.status === 'reviewed' ? 'Đã kiểm tra' : 'Báo nhầm'}</span>`}</div></div></article>`,
          )
          .join('') || '<p class="empty-home">Chưa có cảnh báo.</p>';
      renderReceiver(data.alerts);
    }
    if (loadRule) {
      const r = data.rule;
      $('#home-rule-controls').disabled = false;
      $('#rule-motion').checked = r.motionEnabled;
      $('#rule-sensor').checked = r.sensorEnabled;
      $('#rule-lingering').checked = r.lingeringEnabled;
      $('#rule-person').checked = r.personEnabled;
      $('#rule-unknown').checked = r.unknownEnabled;
      $('#rule-departure').checked = r.departureEnabled;
      $('#rule-offline').checked = r.offlineEnabled;
      $('#rule-start').value = r.startHour;
      $('#rule-end').value = r.endHour;
      $('#rule-seconds').value = r.minimumSeconds;
    }
  } catch (err) {
    if (sequence !== homeRequestSequence) return;
    showHomeFreshness(true);
  }
}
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
async function enableHomeNotifications(status){if(!('Notification' in window)){status.textContent='Trình duyệt không hỗ trợ thông báo.';return;}try{const permission=await Notification.requestPermission();notificationsEnabled=permission==='granted';try{if(notificationsEnabled)sessionStorage.setItem('homesentinel-notify','1');else sessionStorage.removeItem('homesentinel-notify');}catch{}status.className=notificationsEnabled?'status-message success':'status-message';status.textContent=notificationsEnabled?'Đã bật. Giữ tab Người nhận mở để máy kêu khi bạn đang xem cửa sổ khác.':'Bạn chưa cho phép thông báo.';if(notificationsEnabled){$('#home-notifications').textContent='Thông báo đã bật';const other=$('#receiver-notify');if(other)other.textContent='Thông báo đã bật';}}catch{status.textContent='Không thể bật thông báo trên trình duyệt này.';}}
$('#home-notifications').onclick=()=>enableHomeNotifications($('#notification-status'));
$('#receiver-notify').onclick=()=>enableHomeNotifications($('#receiver-status'));
if(notificationsEnabled){$('#home-notifications').textContent='Thông báo đã bật';const other=$('#receiver-notify');if(other)other.textContent='Thông báo đã bật';}
function inboxItems(alerts){const open=(alerts||[]).filter(a=>a.status==='open');const seen=new Set();const items=[];for(const alert of open){if(alert.kind==='offline'){if(seen.has(alert.zone))continue;seen.add(alert.zone);}items.push(alert);}const rank=a=>a.kind==='offline'?1:0;items.sort((a,b)=>rank(a)-rank(b)||new Date(b.createdAt)-new Date(a.createdAt));return items;}
function renderReceiver(alerts){const list=$('#receiver-list');if(!list)return;const items=inboxItems(alerts);list.innerHTML=items.map(a=>{const when=new Date(a.createdAt).toLocaleString('vi-VN',{timeZone:'Asia/Ho_Chi_Minh',hour:'2-digit',minute:'2-digit',day:'2-digit',month:'2-digit'});const detail=a.kind==='offline'?'':`<small>${esc(a.detail)}</small>`;return `<article class="receiver-row"><div><strong>${esc(a.zone)}</strong><span>${esc(a.title)}</span>${detail}<time>${when}</time></div><button class="row-button" type="button" data-open-zone="${esc(a.zone)}" data-open-kind="${esc(a.kind)}" data-open-id="${esc(a.id)}">Xem</button></article>`;}).join('')||'<p class="empty-home">Chưa có tin mới. Khi một khu vực tạo cảnh báo, tin hiện ở đây.</p>';}
function openReceiverZone(zone, kind, id){const camera=receiverZones[zone];const hasEvent=!!kind && kind!=='offline' && kind!=='heartbeat';if(camera&&$('#incident-camera'))$('#incident-camera').value=camera;if($('#incident-type'))$('#incident-type').value=hasEvent?kind:'';if(location.hash!=='#demo-results')location.hash='#demo-results';else showSection();const pending=loadIncidents();const reveal=()=>{document.querySelectorAll('.home-alert-focus').forEach(node=>node.classList.remove('home-alert-focus'));if(hasEvent){$('#home-events')?.scrollIntoView({block:'start'});return;}const card=id?document.querySelector('[data-home-review="'+CSS.escape(id)+'"]')?.closest('.home-alert'):null;if(card){card.classList.add('home-alert-focus');card.scrollIntoView({block:'center'});}else $('#home-alerts')?.scrollIntoView({block:'start'});if($('#home-events')?.textContent.includes('Không có sự kiện'))$('#incident-message').textContent='Cảnh báo mất tín hiệu không có dòng trong nhật ký. Thẻ cảnh báo ở trên là chỗ ghi nhận.';};if(pending?.then)pending.then(reveal);else reveal();}
$('#home-rule-form').onsubmit=async e=>{e.preventDefault();const msg=$('#home-rule-message');try{await api('/api/home/rule',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({sensorEnabled:$('#rule-sensor').checked,lingeringEnabled:$('#rule-lingering').checked,motionEnabled:$('#rule-motion').checked,personEnabled:$('#rule-person').checked,unknownEnabled:$('#rule-unknown').checked,departureEnabled:$('#rule-departure').checked,offlineEnabled:$('#rule-offline').checked,startHour:Number($('#rule-start').value),endHour:Number($('#rule-end').value),minimumSeconds:Number($('#rule-seconds').value)})});msg.className='status-message success';msg.textContent='Đã lưu quy tắc.';await refreshHome();}catch(err){msg.className='status-message';msg.textContent=err.message;}};
let gatewayState=null;
async function refreshGateway(){try{const state=await api('/api/gateway/status');gatewayState=state;$('#gateway-broker').textContent=state.paused?'Đang tạm ngắt':state.brokerState==='online'?'Đã kết nối':state.brokerState==='offline'?'Mất kết nối':'Đang kiểm tra';$('#gateway-pending').textContent=state.pending;$('#gateway-published').textContent=state.published;$('#gateway-last').textContent=state.lastPublished?new Date(state.lastPublished).toLocaleString('vi-VN',{timeZone:'Asia/Ho_Chi_Minh'}):'Chưa có';$('#gateway-toggle').disabled=false;$('#gateway-toggle').textContent=state.paused?'Kết nối lại Kafka':'Mô phỏng mất kết nối';$('#gateway-note').textContent=state.paused?'Đã tạm dừng gửi event. Event mới vẫn được lưu tại gateway.':state.lastError||'Đã gửi tới Kafka không có nghĩa là worker đã xử lý xong.';}catch(err){gatewayState=null;$('#gateway-broker').textContent=authSuspended&&!sessionStorage.getItem('homesentinel-auth')?'Cần đăng nhập':'Gateway không phản hồi';$('#gateway-toggle').textContent=authSuspended?'Đăng nhập để tiếp tục':'Không khả dụng';for(const key of ['pending','published','last'])$('#gateway-'+key).textContent='—';$('#gateway-toggle').disabled=true;$('#gateway-note').textContent=err.message;}}
$('#gateway-toggle').onclick=async()=>{if(!gatewayState)return;const button=$('#gateway-toggle');button.disabled=true;try{await api('/api/gateway/connection',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({paused:!gatewayState.paused})});await refreshGateway();}catch(err){$('#gateway-note').textContent=err.message;button.disabled=false;}};
$('#home-sim-form').onsubmit=async e=>{e.preventDefault();const msg=$('#home-sim-message');const button=e.target.querySelector('button[type=submit]');button.disabled=true;msg.textContent='Đang lưu sự kiện tại gateway…';try{let occurredAt=new Date();if($('#home-time').value==='night'){const vietnam=new Date(Date.now()+7*3600000);occurredAt=new Date(Date.UTC(vietnam.getUTCFullYear(),vietnam.getUTCMonth(),vietnam.getUTCDate(),1-7));}const event={eventId:crypto.randomUUID(),cameraId:$('#home-camera').value,type:$('#home-type').value,occurredAt:occurredAt.toISOString(),durationSeconds:Number($('#home-duration').value),plate:$('#home-plate').value.trim()||null};await post('/api/gateway/events',event);trackJourney(event.eventId,event.type,event.cameraId);msg.className='status-message success';msg.textContent=event.type==='heartbeat'?'Đã lưu heartbeat. Camera cập nhật tín hiệu, không tạo tin cho người nhận.':'Đã lưu trên gateway. Khi quy tắc tạo cảnh báo, tin xuất hiện ở trang Người nhận.';await refreshGateway();setTimeout(()=>loadIncidents(),1500);}catch(err){msg.className='status-message';msg.textContent=err.message;}finally{button.disabled=false;}};
document.addEventListener('click',async e=>{const zoneButton=e.target.closest('[data-open-zone]');if(zoneButton){openReceiverZone(zoneButton.dataset.openZone, zoneButton.dataset.openKind, zoneButton.dataset.openId);return;}const button=e.target.closest('[data-home-review]');if(!button)return;button.disabled=true;$('#home-alert-message').textContent='';try{await post('/api/home/alerts/'+encodeURIComponent(button.dataset.homeReview)+'/review',{status:button.dataset.status});await refreshHome();}catch(err){$('#home-alert-message').textContent=err.message;}finally{if(button.isConnected)button.disabled=false;}});
let polling = false;
async function pollHome() {
  const watchInBackground=notificationsEnabled || document.body.dataset.page==='receiver';
  if (!sessionStorage.getItem('homesentinel-auth') || polling || $('#view-home').hidden) return;
  if (document.hidden && !watchInBackground) return;
  polling = true;
  try {
    const pending = [refreshHome()];
    if ($('#demo-tools').open) pending.push(refreshGateway(), refreshJourney());
    await Promise.allSettled(pending);
  } finally {
    polling = false;
  }
}
setInterval(pollHome, 5000);
document.addEventListener('visibilitychange', pollHome);
const startSignedIn=!!sessionStorage.getItem('homesentinel-auth') || /^(#(devices|demo-results|demo-tools|nhan)|#(phone|person|vehicle|door)-(front|gate|back))$/.test(location.hash);
if (startSignedIn) {
  refreshHome(true);
  loadIncidents();
}
if('serviceWorker' in navigator){
  navigator.serviceWorker.register('/sw.js').catch(()=>{});
  navigator.serviceWorker.addEventListener?.('message',e=>{
    if(e.data?.type==='open-alerts'){
      location.hash='#nhan';
      refreshHome();
    }
  });
}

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
let journeyId = null, journeyType = null, journeyCamera = null, journeyRequestSequence=0, retryingEnrichment=false;
try { journeyId = sessionStorage.getItem('homesentinel-journey-id'); journeyType = sessionStorage.getItem('homesentinel-journey-type'); journeyCamera = sessionStorage.getItem('homesentinel-journey-camera'); } catch {}
function trackJourney(id,type=null,camera=null) {
  journeyId = id; journeyType = type; journeyCamera = camera;
  $('#journey-enrichment').textContent='';$('#retry-enrichment').hidden=true;$('#retry-enrichment-message').textContent='';
  try { sessionStorage.setItem('homesentinel-journey-id', id); if(type)sessionStorage.setItem('homesentinel-journey-type',type);else sessionStorage.removeItem('homesentinel-journey-type'); if(camera)sessionStorage.setItem('homesentinel-journey-camera',camera);else sessionStorage.removeItem('homesentinel-journey-camera'); } catch {}
  refreshJourney();
}
async function updateReceiverStep(processed, id, sequence) {
  const step=$('#journey-receiver'), note=$('#journey-receiver-note');
  if(!step || !note || id!==journeyId || sequence!==journeyRequestSequence) return;
  step.classList.remove('done','noted');
  if(!processed){note.textContent='';return;}
  if(journeyType==='heartbeat'){step.classList.add('noted');note.textContent='Heartbeat chỉ cập nhật tín hiệu camera, không tạo tin cho người nhận.';return;}
  const zone={front:'Sân trước',gate:'Cổng và trước nhà',back:'Sau nhà'}[journeyCamera];
  if(!zone){step.classList.add('noted');note.textContent='Chưa gắn khu vực cho sự kiện này.';return;}
  let alerts=homeSnapshot?.alerts||[];
  try{const data=await api('/api/home');if(id!==journeyId || sequence!==journeyRequestSequence)return;alerts=data.alerts||[];}
  catch{if(id!==journeyId || sequence!==journeyRequestSequence)return;note.textContent='Chưa kiểm tra được hộp tin người nhận.';return;}
  const match=alerts.find(a=>a.kind===journeyType && a.zone===zone);
  if(!match){note.textContent='Worker đã ghi sự kiện. Chưa có tin cho người nhận. Quy tắc giờ hoặc ngưỡng có thể chưa cho tạo cảnh báo.';return;}
  step.classList.add('done');
  note.textContent=match.status==='open' ? 'Tin đang chờ ở trang Người nhận: '+match.zone+'.' : 'Tin này đã được ghi nhận. Cùng loại và cùng camera trong một cửa sổ 5 phút dùng chung một cảnh báo.';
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
    await updateReceiverStep(processed, id, sequence);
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
    for (const step of ['local','broker','worker','receiver']) $('#journey-' + step).classList.remove('done');
    $('#journey-receiver')?.classList.remove('noted');
    $('#journey-receiver-note').textContent='';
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
$('#demo-tools').addEventListener('toggle', event => {
  if (event.currentTarget.open) { refreshGateway(); refreshJourney(); }
});

// Video stays in the browser. A simple frame difference detects motion, not people or vehicles.
function stopPhoneCamera(reason='Camera đã dừng.') {
  cameraGeneration++;
  if(phoneTimer) clearInterval(phoneTimer);phoneTimer=null;
  phoneStream?.getTracks().forEach(track=>track.stop());phoneStream=null;
  const video=$('#phone-video');video.srcObject=null;video.hidden=true;$('#phone-placeholder').hidden=false;
  $('#phone-ai').disabled=false;$('#phone-zone').disabled=false;$('#phone-start').hidden=false;$('#phone-stop').hidden=true;$('#phone-status').textContent=reason;
}
async function startPhoneCamera(scheduleProbe=false){
  if(cameraStarting || phoneStream)return false;
  if (authSuspended || !['member','owner'].includes(currentRole) || !sessionStorage.getItem('homesentinel-auth')) {
    $('#phone-status').textContent='Đăng nhập bằng tài khoản chủ nhà hoặc thành viên để gửi sự kiện.';
    return false;
  }
  window.disarmGuard?.();
  cameraStarting=true;const generation=cameraGeneration;
  const button=$('#phone-start');
  const ai=$('#phone-ai').checked;
  const cameraId=$('#phone-zone').value;
  button.disabled=$('#phone-ai').disabled=$('#phone-zone').disabled=true;
  try {
    if(!navigator.mediaDevices?.getUserMedia) throw new Error('Cần HTTPS hoặc localhost và trình duyệt hỗ trợ camera.');
    const stream=await navigator.mediaDevices.getUserMedia({
      video:{facingMode:{ideal:'environment'},width:{ideal:640},height:{ideal:480}},audio:false
    });
    if(generation!==cameraGeneration || document.hidden || $('#view-home').hidden){stream.getTracks().forEach(track=>track.stop());return false;}
    phoneStream=stream;
    if(scheduleProbe && !withinPhoneSchedule()){stopPhoneCamera('Lịch đã bật; camera sẽ mở trong khung giờ đã chọn khi trang hiển thị.');return true;}
    const video=$('#phone-video');video.srcObject=phoneStream;video.hidden=false;$('#phone-placeholder').hidden=true;await video.play();
    if(generation!==cameraGeneration || !phoneStream)return false;
    button.hidden=true;
    $('#phone-stop').hidden=false;
    const status=$('#phone-status');
    status.textContent=ai?'Đang tải bộ nhận diện người…':'Đang quan sát chuyển động.';
    phoneStream.getVideoTracks()[0].addEventListener('ended',()=>{
      if(generation===cameraGeneration)stopPhoneCamera('Camera đã ngừng. Hãy bật lại nếu muốn tiếp tục.');
    });
    const model=ai ? await getPersonDetector() : null;
    if(generation!==cameraGeneration || !phoneStream)return false;
    if(ai)status.textContent='Đang quan sát chuyển động và người ở lâu.';
    const presence=createPresenceDetector();
    const canvas=document.createElement('canvas');
    canvas.width=64; canvas.height=48;
    const ctx=canvas.getContext('2d',{willReadFrequently:true});
    const gray=new Uint8Array(64*48);
    let initialized=false, sampling=false, lastMotion=-Infinity, lastHeartbeat=-Infinity;
    phoneTimer=setInterval(async()=>{
      if(!phoneStream || video.readyState<2 || sampling || document.hidden)return;
      sampling=true;
      try {
        ctx.drawImage(video,0,0,64,48);
        const pixels=ctx.getImageData(0,0,64,48).data;
        let changed=0;
        for(let i=0;i<gray.length;i++) {
          const j=i*4, value=Math.floor((pixels[j]+pixels[j+1]+pixels[j+2])/3);
          if(Math.abs(gray[i]-value)>30)changed++;
          gray[i]=value;
        }
        const motion=initialized && changed/gray.length>.15;
        initialized=true;
        const people=model ? await detectPeople(model,video) : [];
        if(generation!==cameraGeneration || document.hidden)return;
        const now=performance.now();
        const durationSeconds=presence(people.length>0,now);
        const type=durationSeconds?'person_lingering':motion && now-lastMotion>=30000?'motion_detected':'heartbeat';
        if(type==='heartbeat' && now-lastHeartbeat<60000)return;
        if(type==='motion_detected')lastMotion=now;
        lastHeartbeat=now;
        const event={eventId:crypto.randomUUID(),cameraId,type,occurredAt:new Date().toISOString(),durationSeconds,plate:null};
        try {
          await post('/api/gateway/events?live=1',event);
          if(generation!==cameraGeneration)return;
          status.textContent=type==='heartbeat'?'Đang quan sát. Đã gửi tín hiệu camera.':'Đã gửi sự kiện · '+homeTypes[type];
          if(type!=='heartbeat') {
            if($('#demo-tools').open)trackJourney(event.eventId);
            setTimeout(()=>{if(generation===cameraGeneration)loadIncidents();},2000);
          }
        } catch {
          if(generation===cameraGeneration)status.textContent='Không gửi được sự kiện. Kiểm tra kết nối.';
        }
      } catch {
        if(generation===cameraGeneration)stopPhoneCamera('Không thể phân tích hình ảnh. Hãy bật lại camera.');
      } finally { sampling=false; }
    },1000);
    return true;
  } catch(error) {
    if(generation===cameraGeneration)stopPhoneCamera(error.message||'Không thể mở camera. Kiểm tra quyền truy cập.');
    return false;
  } finally {
    button.disabled=false;
    cameraStarting=false;
  }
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
    disablePhoneSchedule();stopPhoneCamera('Đã dừng khi đóng camera điện thoại.');
  }
});
document.addEventListener('visibilitychange',()=>{if(document.hidden && (phoneStream || cameraStarting))stopPhoneCamera('Camera đã dừng vì trang không còn hiển thị.');else if(!document.hidden)checkPhoneSchedule();});

// Existing links are just presets. Only a signed-in owner can explicitly
// create an invitation. Never put a credential on a manually entered origin.
let linkGeneration=0, linkTimer;
const quickSensorMode=()=>$('#link-mode').value==='quick-sensor';
const quickPath=()=>'/api/guard/quick-camera/zones/'+$('#link-zone').value;
function clearLink() {
  linkGeneration++;
  clearTimeout(linkTimer);
  $('#link-qr').replaceChildren();
  $('#link-qr').hidden=true;
}
function drawLink(link) {
  const qr=qrcode(0,'M');
  qr.addData(link);
  qr.make();
  const box=$('#link-qr');
  box.innerHTML=qr.createSvgTag({cellSize:5,margin:20,scalable:true});
  box.hidden=false;
}
function renderPhoneLink() {
  clearLink();
  const quick=quickSensorMode()||$('#link-mode').value==='quick';
  $('#quick-actions').hidden=!quick;
  $('#invite-night').hidden=!quick||quickSensorMode();
  $('#allow-night').checked=false;
  $('#invite-evidence').hidden=!quick||quickSensorMode();
  $('#allow-evidence').checked=false;
  $('#regular-address').hidden=$('#use-here').hidden=quick;
  $('.quick-local').hidden=!quick;
  const info=$('#link-info');
  $('#link-help').textContent=quickSensorMode()?'Gắn máy vào cửa hoặc xe. Cảm biến gửi tín hiệu cho đúng khu vực trong tối đa 12 giờ. Dùng một máy khác làm camera.':quick?
    'Quét mã bằng điện thoại cũ, không cần đăng nhập. Máy gửi chuyển động, mức sáng và cảnh báo pin cho khu vực đã chọn trong tối đa 12 giờ.':
    'Dùng cùng Wi-Fi, quét mã rồi đăng nhập vào cùng nhà trên điện thoại.';
  if (quick) {
    $('#quick-invite').disabled=$('#quick-revoke').hidden=true;
    if (currentRole!=='owner') {
      info.textContent='Chủ nhà cần đăng nhập để tạo mã kết nối nhanh.';
      return;
    }
    info.textContent='Đang kiểm tra liên kết…';
    checkQuickState(linkGeneration);
    return;
  }
  const link=phoneLink($('#link-server').value,$('#link-zone').value,$('#link-mode').value);
  if (!link) {
    info.textContent='Nhập địa chỉ HTTPS của HomeSentinel mà điện thoại truy cập được trên mạng nội bộ.';
    return;
  }
  info.textContent=link;
  try {drawLink(link);} catch { info.textContent+=' · Mở đường dẫn này trên điện thoại.'; }
}
async function checkQuickState(generation) {
  const info=$('#link-info');
  try {
    const state=await api(quickPath()+'/'+(quickSensorMode()?'?sensor=1':''));
    if(generation!==linkGeneration)return;
    const reachable=!!phoneLink(location.origin,'front');
    $('#quick-invite').disabled=!reachable;
    $('#quick-revoke').hidden=!state.pending && !state.pairedUntil;
    $('#quick-revoke').disabled=false;
    if(!state.pending) {
      $('#link-qr').replaceChildren();
      $('#link-qr').hidden=true;
    }
    const paired=state.pairedUntil?'Đã ghép máy đến '+new Date(state.pairedUntil).toLocaleString('vi-VN')+'. ':'';
    info.textContent=paired+(!reachable?'Mở bảng điều khiển bằng địa chỉ HTTPS dùng chung trên Wi-Fi để tạo mã.':
      state.pending?'Mã chỉ dùng một lần, hết hạn sau 5 phút. Giữ mã riêng tư.':
      paired?'Ghép máy mới sẽ thay thế máy đang dùng.':'Chỉ chia sẻ mã với máy bạn muốn dùng làm camera.');
    if(state.pending)linkTimer=setTimeout(()=>checkQuickState(generation),4000);
  } catch {
    if(generation!==linkGeneration)return;
    clearLink();
    info.textContent='Không kiểm tra được trạng thái. Mở lại mục này để thử lại.';
  }
}
async function changeQuickLink(action) {
  clearLink();
  const generation=linkGeneration;
  $('#quick-invite').disabled=$('#quick-revoke').disabled=true;
  try {
    const flags=new URLSearchParams();
    if(quickSensorMode())flags.set('sensor','1');
    else if(action==='invite'){
      if($('#allow-night').checked)flags.set('night','1');
      if($('#allow-evidence').checked)flags.set('evidence','1');
    }
    const result=await post(quickPath()+'/'+action+(flags.size?'?'+flags:''),{});
    if(generation!==linkGeneration)return;
    if(action==='invite')drawLink(location.origin+(quickSensorMode()?'/sense.html#':'/camera.html#')+result.secret);
    await checkQuickState(generation);
  } catch {
    if(generation!==linkGeneration)return;
    $('#link-info').textContent='Chưa xác nhận được thay đổi. Mở lại mục này để kiểm tra.';
    $('#quick-revoke').hidden=$('#quick-revoke').disabled=false;
  }
}
$('#allow-evidence').onchange=$('#allow-night').onchange=()=>{
  clearLink();
  checkQuickState(linkGeneration);
};
$('#quick-invite').onclick=()=>{
  if(currentRole==='owner' && phoneLink(location.origin,'front'))changeQuickLink('invite');
};
$('#quick-revoke').onclick=()=>{
  if(confirm('Hủy mã và ngắt quyền gửi của thiết bị đã chọn ở khu vực này?'))changeQuickLink('revoke');
};
if(phoneLink(location.origin,'front'))$('#link-server').value=location.origin;
$('#link-server').addEventListener('input',renderPhoneLink);
$('#link-mode').addEventListener('change',renderPhoneLink);
$('#link-zone').addEventListener('change',renderPhoneLink);
$('#add-phone').onclick=()=>{
  const setup=$('#phone-setup');
  setup.hidden=!setup.hidden;
  $('#add-phone').setAttribute('aria-expanded',String(!setup.hidden));
  if(setup.hidden)return clearLink();
  if(currentRole==='owner' && phoneLink(location.origin,'front'))$('#link-mode').value='quick';
  renderPhoneLink();
  setup.scrollIntoView({block:'nearest'});
};
closeLinkOnAuth=()=>{
  clearLink();
  $('#phone-setup').hidden=true;
  $('#add-phone').setAttribute('aria-expanded','false');
};
document.addEventListener('visibilitychange',()=>{
  if(document.hidden && (quickSensorMode()||$('#link-mode').value==='quick'))closeLinkOnAuth();
});
window.addEventListener('pagehide',closeLinkOnAuth);
function openPhone(zone,mode) {
  const sensor=mode==='door'||mode==='vehicle';
  const panel=$(sensor?'#sensor-panel':'#phone-demo');
  if(sensor && !$('#sensor-mode').disabled) {
    $('#sensor-zone').value=zone;
    $('#sensor-mode').value=mode;
  } else if(!sensor && !phoneStream && !cameraStarting && !scheduleEnabled) {
    $('#phone-zone').value=zone;
    $('#phone-ai').checked=mode==='person';
  }
  panel.open=true;
  panel.scrollIntoView({block:'start'});
}
$('#use-here').onclick=event=>{
  event.preventDefault();
  openPhone($('#link-zone').value,$('#link-mode').value);
};
const sectionLinks = document.querySelectorAll('nav a');
function showSection() {
  const linkedZone=/^#(phone|person|door|vehicle)-(front|gate|back)$/.exec(location.hash);
  const page=linkedZone || location.hash==='#devices' ? 'devices'
    : location.hash==='#nhan' ? 'receiver'
    : ['#demo-results','#demo-tools','#evidence'].includes(location.hash) ? 'alerts' : 'home';
  document.body.dataset.page=page;
  const active=page==='devices'?'#devices':page==='alerts'?'#demo-results':page==='receiver'?'#nhan':'#overview';
  for(const link of sectionLinks) {
    if(link.hash===active)link.setAttribute('aria-current','page');
    else link.removeAttribute('aria-current');
  }
  $('#cam-options').open=false;
  if(linkedZone)openPhone(linkedZone[2],linkedZone[1]);
  else if (location.hash==='#demo-tools' || location.hash==='#evidence') {
    $(location.hash).open=true;
    $(location.hash).scrollIntoView();
  } else window.scrollTo(0,0);
}
showSection();
window.addEventListener('hashchange',showSection);
