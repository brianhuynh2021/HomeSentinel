const $ = id => document.getElementById(id);
let token = sessionStorage.getItem('hs-lite-token') || '';
let paired = null;
let pc, liveId, liveTimer;

function note(id, text) { $(id).textContent = text || ''; }
async function api(path, options = {}) {
  const headers = { ...(options.headers || {}) };
  if (token) headers.Authorization = 'Bearer ' + token;
  const response = await fetch(path, { ...options, headers });
  const text = await response.text();
  let body = null;
  if (text) { try { body = JSON.parse(text); } catch { body = { message: text }; } }
  if (response.status === 401 && path !== '/api/auth/login') { token = ''; sessionStorage.removeItem('hs-lite-token'); showLogin(); }
  if (!response.ok) throw new Error((body && body.message) || ('Máy chủ trả ' + response.status));
  return body;
}
function showLogin() { $('login-box').hidden = false; $('home').hidden = true; }
function showHome() { $('login-box').hidden = true; $('home').hidden = false; if (location.protocol === 'https:') $('server').value = location.origin; }

$('login').onclick = async () => {
  note('login-note', '');
  try {
    const session = await api('/api/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username: $('username').value.trim(), password: $('password').value }) });
    token = session.accessToken;
    sessionStorage.setItem('hs-lite-token', token);
    $('password').value = '';
    showHome();
    await refresh();
  } catch (error) { note('login-note', error.message); }
};

$('save-mail').onclick = async () => {
  const emails = $('emails').value.split(/\n+/).map(x => x.trim()).filter(Boolean);
  try {
    const saved = await api('/api/guard/settings', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ recipientEmails: emails }) });
    note('mail-note', 'Đã lưu ' + saved.recipientEmails.length + ' email.');
  } catch (error) { note('mail-note', error.message); }
};

async function refresh() {
  try {
    const settings = await api('/api/guard/settings');
    if (!$('emails').value) $('emails').value = (settings.recipientEmails || []).join('\n');
    note('mail-note', settings.mailReady ? 'SMTP đã sẵn sàng.' : 'Chưa có cấu hình SMTP trên máy chủ.');
    const names = { front: 'Sân trước', gate: 'Cổng và trước nhà', back: 'Sau nhà' };
    const devices = await api('/api/guard/devices');
    $('devices').textContent = devices.length ? devices.map(device => {
      const state = device.online ? 'Đang kết nối' : (device.state || 'Chưa báo');
      const battery = device.batteryPercent == null ? '' : ' · pin ' + device.batteryPercent + '%';
      return (names[device.cameraId] || device.cameraId) + ': ' + state + battery;
    }).join('\n') : 'Chưa có điện thoại được ghép nối.';
    const alerts = await api('/api/guard/alerts');
    $('alerts').textContent = alerts.length ? alerts.map(item => new Date(item.createdAt).toLocaleString('vi-VN') + ' · ' + (names[item.cameraId] || item.cameraId) + ' · ' + item.title).join('\n') : 'Chưa có.';
  } catch (error) { note('pair-note', error.message); }
}
$('refresh').onclick = refresh;

$('pair').onclick = async () => {
  note('pair-note', '');
  try {
    const server = new URL($('server').value.trim());
    if (server.protocol !== 'https:' || server.pathname !== '/') throw new Error('Nhập địa chỉ gốc HTTPS, ví dụ https://ten-mien.');
    const camera = $('zone').value;
    if (paired) await api('/api/guard/devices/' + paired + '/pairing', { method: 'DELETE' }).catch(() => {});
    const pairing = await api('/api/guard/devices/' + camera + '/pairing', { method: 'POST' });
    paired = camera;
    const link = 'homesentinel://pair?' + new URLSearchParams({ server: server.origin, camera, code: pairing.code });
    const qr = qrcode(0, 'M');
    qr.addData(link);
    qr.make();
    $('qr').innerHTML = qr.createSvgTag({ cellSize: 4, margin: 4, scalable: true });
    note('pair-note', 'Quét bằng HomeSentinel Guard. Mã dùng một lần và hết hạn sau 5 phút.');
  } catch (error) { note('pair-note', error.message); }
};
$('cancel').onclick = async () => {
  if (!paired) { $('qr').replaceChildren(); return; }
  try { await api('/api/guard/devices/' + paired + '/pairing', { method: 'DELETE' }); paired = null; $('qr').replaceChildren(); note('pair-note', 'Đã hủy mã.'); }
  catch (error) { note('pair-note', error.message); }
};
$('revoke').onclick = async () => {
  const camera = $('zone').value;
  if (!confirm('Thu hồi điện thoại ở khu vực này?')) return;
  try { await api('/api/guard/devices/' + camera + '/token', { method: 'DELETE' }); note('pair-note', 'Đã thu hồi. App sẽ dừng khi gọi máy chủ.'); await refresh(); }
  catch (error) { note('pair-note', error.message); }
};

function stopWatch() {
  clearTimeout(liveTimer);
  if (liveId) api('/api/guard/watch/' + $('zone').value, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ id: liveId, stop: true }) }).catch(() => {});
  liveId = null;
  pc?.close();
  pc = null;
  $('video').srcObject = null;
}
$('watch-stop').onclick = () => { stopWatch(); note('watch-note', 'Đã đóng.'); };
$('watch').onclick = async () => {
  stopWatch();
  note('watch-note', 'Đang kết nối. Hãy bật xem trực tiếp trên điện thoại.');
  try {
    const camera = $('zone').value;
    const send = body => api('/api/guard/watch/' + camera, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    const ice = await send({});
    pc = new RTCPeerConnection({ iceServers: ice.ice || [] });
    pc.addTransceiver('video', { direction: 'recvonly' });
    pc.ontrack = event => { $('video').srcObject = new MediaStream([event.track]); };
    await pc.setLocalDescription(await pc.createOffer());
    const start = Date.now();
    while (pc.iceGatheringState !== 'complete' && Date.now() - start < 6000) await new Promise(resolve => setTimeout(resolve, 100));
    liveId = (await send({ sdp: pc.localDescription.sdp })).id;
    const poll = async () => {
      if (!liveId) return;
      try {
        const answer = await send({ id: liveId });
        if (answer.sdp && !pc.remoteDescription) await pc.setRemoteDescription({ type: 'answer', sdp: answer.sdp });
        if (pc.connectionState === 'connected') note('watch-note', 'Đang xem.');
        liveTimer = setTimeout(poll, pc.remoteDescription ? 5000 : 1500);
      } catch (error) { note('watch-note', error.message); }
    };
    poll();
  } catch (error) { note('watch-note', error.message); }
};

if (token) { showHome(); refresh(); }
