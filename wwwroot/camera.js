'use strict';
const find = (selector) => document.querySelector(selector);
const video = find('#video'),
  screenBox = find('.screen'),
  frame = find('#frame');
const selection = find('#selection'),
  statusLine = find('#status');
const full = { x: 0, y: 0, w: 1, h: 1 };
const names = { front: 'Sân trước', gate: 'Cổng và trước nhà', back: 'Sau nhà' };
const canvas = document.createElement('canvas');
canvas.width = 80;
canvas.height = 60;
const ctx = canvas.getContext('2d', { willReadFrequently: true });
const pendingSignals = new Set();
let invitation = '',
  grant = null,
  claiming = false;
const captures = window.incidentCapture?.();
let dashboard = false, fast = false, proofEnabled = false, seenAt = -Infinity;
let overnight = false, album, laptop, pairing, alarm, alarmEnd;
const watchLog = [];
function silenceLaptop() {
  clearInterval(alarm);
  clearTimeout(alarmEnd);
  alarm = null;
  find('#alarm-off').hidden = true;
  find('#alarm-test').hidden = phase === 'off' || !find('#sound').checked;
}
function ringLaptop() {
  if (!find('#sound').checked || alarm) return;
  if (audio?.state !== 'running') {
    find('#alarm-info').textContent = 'Còi chưa sẵn sàng. Bấm Thử còi để cho phép âm thanh.';
    return;
  }
  night.silence();
  find('#alarm-test').hidden = true;
  find('#alarm-off').hidden = false;
  chime();
  alarm = setInterval(chime,900);
  alarmEnd = setTimeout(silenceLaptop,15000);
}
function setupLaptop(plan, user, secret) {
  overnight = true;
  find('#mode').textContent = 'Canh đêm · Laptop';
  find('#destination').textContent = 'Webcam liên tục · Giữ nắp mở, cắm sạc và để tab hiển thị.';
  find('#alarm-off').onclick = silenceLaptop;
  find('#alarm-test').onclick = async () => {
    const current = audio;
    if (!current) return;
    try {
      await current.resume();
      if (audio !== current) return;
      night.silence();
      chime();
      find('#alarm-info').textContent = 'Nếu không nghe thấy còi, hãy kiểm tra loa và âm lượng.';
    } catch { find('#alarm-info').textContent = 'Không phát được còi.'; }
  };
  album = laptopAlbum(evidenceChoice);
  if (plan.share && secret && user?.role === 'owner' && Object.hasOwn(names,plan.zone) &&
      Date.parse(user.expiresAt) > Date.now()) pairing = { zone:plan.zone, secret };
  else if (plan.share) find('#laptop-link').textContent = 'Phiên đã hết · Chỉ canh tại máy';
}
function note(text) {
  const time = new Date().toLocaleTimeString('vi-VN');
  watchLog.unshift(time + '   ' + text);
  watchLog.length = Math.min(5,watchLog.length);
  const list = find('#watch-timeline');
  list.replaceChildren?.(...watchLog.map(line => {
    const li = document.createElement('li');
    li.textContent = line;
    return li;
  }));
}
function evidenceChoice() {
  if (overnight) {
    proofEnabled = !!album?.active();
    find('#privacy-text').textContent = proofEnabled ? 'Lưu ảnh mã hóa trên laptop · 24 giờ' : 'Không lưu ảnh, không ghi video';
    return;
  }
  proofEnabled = !!(grant?.evidence && find('#capture-enabled').checked);
  find('#privacy-text').textContent = proofEnabled
    ? 'Lưu vùng canh khi có sự kiện · Clip không âm thanh · 24 giờ'
    : 'Không lưu ảnh, không ghi video';
}
find('#capture-enabled').onchange = evidenceChoice;
function launchFromHome() {
  if (!location.hash.startsWith('#protect.')) return false;
  const nonce = location.hash.slice(9);
  history.replaceState(null, '', location.pathname);
  try {
    const plan = JSON.parse(sessionStorage.getItem('hs-protect'));
    sessionStorage.removeItem('hs-protect');
    const secret = sessionStorage.getItem('homesentinel-auth');
    const user = JSON.parse(sessionStorage.getItem('homesentinel-user'));
    if (!plan || !nonce || plan.nonce !== nonce || !Number.isFinite(plan.time)
        || Math.abs(Date.now() - plan.time) > 30000) throw new Error();
    if (plan.overnight === true && plan.local === true) setupLaptop(plan,user,secret);
    if (!plan.local) {
      if (!secret || user?.role !== 'owner' || !Object.hasOwn(names,plan.zone)
          || !(Date.parse(user.expiresAt) > Date.now())) throw new Error();
      dashboard = true;
      grant = { cameraId: plan.zone, secret, night: true, evidence: true, expiresAt: user.expiresAt };
      find('#capture-enabled').checked = plan.evidence;
      describeGrant();
    }
    if (plan.auto) startNow();
    else openCamera();
  } catch { statusLine.textContent = 'Mở lại trang chính và đăng nhập để bắt đầu canh.'; }
  return true;
}
function describeGrant() {
  find('#mode').textContent = dashboard ? 'Camera máy này' : names[grant.cameraId] + ' · Đã liên kết';
  find('#destination').textContent = 'Gửi tín hiệu về nhà đến ' +
    new Date(grant.expiresAt).toLocaleTimeString('vi-VN') + '. Giữ tab này hiển thị.';
  find('#save-choice').hidden = !grant.evidence;
  if (!grant.evidence) find('#capture-enabled').checked = false;
  evidenceChoice();
}
function readInvitation() {
  if (!location.hash) return;
  if (location.hash === '#album' && phase === 'off' && !grant && !invitation && !claiming) {
    history.replaceState(null, '', location.pathname);
    if (!overnight) setupLaptop({});
    setPhase('off');
    find('#local-photos').open = true;
    find('#album-key').focus();
    return;
  }
  const code = location.hash.slice(1);
  history.replaceState(null, '', location.pathname);
  if (overnight || phase !== 'off' || claiming || grant) {
    statusLine.textContent = 'Để đổi liên kết, hãy mở mã mới trong tab khác.';
    return;
  }
  invitation = code;
  find('#mode').textContent = 'Liên kết với nhà';
  find('#destination').textContent =
    'Máy gửi tín hiệu và thay thế camera nhanh cũ ở khu vực này. Mặc định không gửi ảnh hoặc clip.';
  find('#protect').textContent = 'Liên kết và bật camera';
  find('#save-choice').hidden = false;
  find('#sound').checked = false;
}
let stream = null,
  epoch = 0,
  alternate = null,
  requestedLens = null,
  phase = 'off',
  timer = null,
  wake = null,
  audio = null;
let asset = null,
  editingAsset = false,
  assetMeter,
  scene,
  lastAsset,
  lastAssetSent,
  assetCandidate,
  lastFault,
  faultSent;
const assetBox = find('#asset-box');
function paintAsset(rect) {
  assetBox.hidden = !rect;
  find('#clear-asset').hidden = !rect;
  if (rect)
    Object.assign(assetBox.style, {
      left: 100 * rect.x + '%',
      top: 100 * rect.y + '%',
      width: 100 * rect.w + '%',
      height: 100 * rect.h + '%',
    });
}
function editLayer(value) {
  editingAsset = value;
  find('#edit-asset').ariaPressed = String(value);
  find('#edit-watch').ariaPressed = String(!value);
  find('#zone-tip').textContent = value
    ? 'Kéo khung vàng quanh xe hoặc đồ cần giữ, bên trong vùng canh. Hai lần thay đổi hình ảnh gần nhau sẽ được ưu tiên.'
    : 'Kéo để chọn vùng canh. Phần bên ngoài được bỏ qua khi đo chuyển động.';
}
find('#edit-watch').onclick = () => editLayer(false);
find('#edit-asset').onclick = () => editLayer(true);
find('#clear-asset').onclick = () => {
  asset = null;
  paintAsset(null);
  editLayer(false);
};
let area = full,
  drag = null,
  measure,
  lastFrame = -1,
  lastFresh,
  lastMove,
  lastBeep,
  lastSend;
let lastMotionSent,
  sending = false,
  countdownEnd,
  aspect = 0;
let night = null,
  walkMask = 0;
function showWalk(mask) {
  walkMask = mask;
  ['left', 'middle', 'right'].forEach((id, i) => {
    const node = find('#walk-' + id);
    const hit = !!(mask & (1 << i));
    node.classList.toggle('seen', hit);
    node.textContent = (hit ? '✓ ' : '') + ['Trái', 'Giữa', 'Phải'][i];
  });
}
let frameRequest = null,
  presented = 0;

const power = find('#power');
let nextCheck, closeAt, cap, deviceId, wakeDeadline, allowWakeAt;
power.onchange = () => {
  find('#power-hint').textContent =
    {
      event:
        'Mở 15 giây khi có tín hiệu. Hãy bật micro hoặc liên kết cảm biến bên dưới. Máy có thể bỏ sót người đi qua im lặng.',
      balanced: 'Kiểm tra 10 giây sau mỗi phút nghỉ. Có thể bật thêm micro hoặc cảm biến để mở sớm hơn.',
      continuous: 'Camera luôn mở khi canh. Nên dùng khi có nguồn điện.',
    }[power.value] || '';
};
power.onchange();

function setPhase(next) {
  document.body.dataset.phase = phase = next;
  const off = next === 'off',
    preview = next === 'preview',
    paused = next === 'waiting' || next === 'waking',
    armed = next === 'armed' || paused;
  find('#watch-panel').hidden = !armed && next !== 'countdown';
  find('#protect').hidden = !off;
  find('#save-choice').hidden = (!off && !preview) || !(grant?.evidence || invitation);
  find('#zone-tools').hidden = !preview;
  find('#power-settings').hidden = !preview || overnight;
  if (overnight) {
    find('#laptop-tools').hidden = next === 'opening';
    find('#album-save').hidden = off;
    find('#album-open').hidden = !off;
    find('#alarm-test').hidden = !armed || !find('#sound').checked || !!alarm;
    if (off) find('#alarm-info').textContent = '';

    if (armed && find('#sound').checked && audio?.state !== 'running')
      find('#alarm-info').textContent = 'Bấm Thử còi để cho phép âm thanh.';
  }
  find('#resting').hidden = !paused;
  find('#check-now').hidden = next !== 'waiting';
  find('#preview-choice').hidden = !off;
  find('#arm').hidden = !preview;
  find('#flip').hidden = !alternate || !(preview || (fast && (next === 'countdown' || next === 'armed')));
  find('#stop').hidden = off;
  find('#stop').textContent = armed ? 'Dừng bảo vệ' : next === 'countdown' ? 'Hủy và tắt camera' : 'Tắt camera';
  find('#illustration').hidden = !off && next !== 'opening';
  frame.hidden = find('.diagnostics').hidden = off || paused || next === 'opening';
  find('#countdown').hidden = next !== 'countdown';
  find('#walk-test').hidden = find('#night-settings').hidden = !preview;
  find('#audio-choice').hidden = armed || next === 'countdown';
  find('#reset').disabled = !preview || area === full;
  find('#badge').textContent = {
    off: 'Chưa mở camera',
    opening: 'Đang mở…',
    preview: 'Thử góc nhìn',
    countdown: 'Chuẩn bị',
    waiting: 'Camera đã tắt',
    waking: 'Đang mở lại…',
    armed: 'Đang canh',
  }[next];
  find('#title').textContent = {
    off: 'Camera máy này',
    opening: 'Cho phép dùng camera',
    preview: 'Thử đi ngang qua.',
    countdown: 'Đặt máy xuống.',
    waiting: 'Đang chờ tín hiệu',
    waking: 'Đang kiểm tra',
    armed: overnight ? 'Đang canh đêm' : 'Đang canh chuyển động',
  }[next];
  find('#guide').textContent = {
    off: 'Đặt máy cố định. Camera bắt đầu canh sau 5 giây.',
    opening: 'Camera cần quyền truy cập hình ảnh. Không cần micro.',
    preview:
      'Kéo trên hình để khoanh vùng cần canh hoặc dùng toàn khung. Đi thử từ trái qua phải. Dấu ✓ cho biết phần hình đã thấy chuyển động.',
    countdown: 'Máy sẽ bắt đầu sau 5 giây. Giữ nguyên vị trí điện thoại.',
    waiting:
      'Không thấy chuyển động khi camera nghỉ. Giữ trang hiển thị và màn hình mở khóa để nhận tín hiệu.',
    waking: 'Giữ trang hiển thị trong khi máy mở lại camera.',
    armed: 'Giữ trang này hiển thị. Ẩn trang hoặc khóa màn hình sẽ dừng camera.',
  }[next];
}
async function request(path, secret, body, media = null) {
  const base = dashboard ? '/api/guard/quick-camera/zones/' + grant.cameraId + '/watch/' : '/api/guard/quick-camera/';
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 10000);
  const abort = () => controller.abort();
  media?.signal.addEventListener('abort',abort,{once:true});
  try {
    return await fetch(base + path, {
      method: 'POST',
      credentials: 'omit',
      cache: 'no-store',
      redirect: 'error',
      headers: { Authorization: (dashboard ? 'Bearer ' : 'Camera ') + secret,
        'Content-Type': 'application/json', ...media?.headers },
      body: media ? body : JSON.stringify(body),
      signal: controller.signal,
    });
  } finally {
    clearTimeout(timeout);
    media?.signal.removeEventListener('abort',abort);
  }
}
async function link() {
  if (!/^[0-9a-f]{64}$/i.test(invitation)) throw new Error('Mã không hợp lệ. Hãy quét lại mã QR.');
  const response = await request('claim', invitation, {});
  if (!response.ok)
    throw new Error(
      response.status === 401
        ? 'Mã đã hết hạn hoặc đã sử dụng. Hãy tạo mã mới.'
        : 'Chưa thể liên kết. Kiểm tra kết nối và thử lại.',
    );
  grant = await response.json();
  invitation = '';
  describeGrant();
  find('#protect').textContent = 'Bật camera';
}
function revokeLink() {
  stop(dashboard ? 'Phiên đã hết. Về trang chính và đăng nhập lại để canh.' : 'Quyền gửi đã hết hoặc bị thu hồi. Quét mã mới để liên kết lại.');
  grant = null;
  dashboard = false;
  evidenceChoice();
  find('#save-choice').hidden = true;
  find('#mode').textContent = 'Camera tại chỗ';
  find('#destination').textContent = 'Không gửi dữ liệu về nhà.';
}
function capture(reason) {
  if (overnight) {
    if (album.active()) captures?.save(video,area,reason,album.save,note,true);
    return;
  }
  if (!proofEnabled || !grant) return;
  const secret = grant.secret;
  captures?.save(video, area, reason, (photo, clip, signal, confirmed) =>
    request('evidence', secret, new Blob(clip ? [photo,clip] : [photo]), {
      signal, headers: { 'Content-Type': 'application/octet-stream', 'X-Photo-Bytes': String(photo.size),
        'X-Clip-Type': clip?.type || '', 'X-Reason': confirmed }
    }), note);
}
function prepareNight() {
  night?.dispose();
  night = createNightGuard(
    stream.getVideoTracks()[0],
    !!grant?.night,
    () => request('night', grant.secret, {}),
    revokeLink,
    stop,
    wakeCamera,
  );
}
async function send(type, session) {
  if (sending) {
    if (type !== 'heartbeat') pendingSignals.add(type);
    return;
  }
  sending = true;
  try {
    const response = await request('signal', grant.secret, { type, light: night.health() });
    if (session !== epoch) return;
    if (response.status === 401 || response.status === 403) {
      revokeLink();
      return;
    }
    if (!response.ok) throw new Error();
    statusLine.textContent =
      ({
        heartbeat: 'Đã gửi tín hiệu',
        person_seen: 'Đã báo phát hiện người',
        asset_motion: 'Đã báo chuyển động vùng tài sản',
        camera_moved: 'Đã báo thay đổi góc nhìn',
        camera_obstructed: 'Đã báo hình tối đen',
      }[type] || 'Đã gửi báo chuyển động') +
      ' · ' +
      new Date().toLocaleTimeString('vi-VN');
  } catch {
    if (session === epoch)
      statusLine.textContent = 'Chưa xác nhận gửi được tín hiệu. Kiểm tra mạng. Máy vẫn canh tại chỗ.';
  } finally {
    if (session === epoch) {
      sending = false;
      const next = pendingSignals.values().next().value;
      if (next && grant) {
        pendingSignals.delete(next);
        send(next,session);
      }
    }
  }
}
let armGeneration = 0;
function releaseMonitoring() {
  if (overnight) {
    silenceLaptop();
    album.lock();
    const laptopWasLinked = !!(pairing || laptop);
    laptop?.close();
    laptop = null;
    pairing = null;
    if (laptopWasLinked) find('#laptop-link').textContent = 'Đã ngừng liên kết. Chọn lại từ trang chính để ghép.';
  }
  armGeneration++;
  scene = null;
  wake?.release().catch(() => {});
  wake = null;
  audio?.close().catch(() => {});
  audio = null;
  find('#wake').textContent = '';
}
function stop(message = 'Camera đã tắt.') {
  epoch++;
  alternate = requestedLens = null;
  pendingSignals.clear();
  captures?.cancel();
  clearInterval(timer);
  night?.dispose();
  night = null;
  releaseVideo();
  sending = false;
  drag = null;
  releaseMonitoring();
  statusLine.textContent = message;
  setPhase('off');
}
function releaseVideo() {
  if (frameRequest !== null) video.cancelVideoFrameCallback(frameRequest);
  frameRequest = null;
  const old = stream;
  stream = video.srcObject = null;
  old?.getTracks().forEach((track) => track.stop());
}
function fitFrame() {
  if (!stream || phase === 'waking') return;
  if (!video.videoWidth || !video.videoHeight) return;
  const ratio = video.videoWidth / video.videoHeight;
  const width = Math.min(screenBox.clientWidth, screenBox.clientHeight * ratio);
  frame.style.width = width + 'px';
  frame.style.height = width / ratio + 'px';
  if (aspect && Math.abs(aspect - ratio) > 0.02 && phase !== 'off' && phase !== 'opening') {
    drag = null;
    const cropped = area !== full || !!asset;
    asset = null;
    paintAsset(null);
    editLayer(false);
    selectArea(full);
    if (cropped) {
      releaseMonitoring();
      prepareNight();
      setPhase('preview');
      statusLine.textContent = 'Khung hình đã xoay. Chọn lại vùng và bật canh lại.';
    }
  }
  aspect = ratio;
}
function selectArea(rect) {
  area = rect;
  if (!drag) {
    measure = createPlacementMeter(80, 60);
    assetMeter = createPlacementMeter(80, 60);
    if (asset) {
      asset = clipAsset(asset, area);
      paintAsset(asset);
    }
    assetCandidate = lastAsset = -Infinity;
    showWalk(0);
  }
  lastMove = -Infinity;
  Object.assign(selection.style, {
    left: 100 * rect.x + '%',
    top: 100 * rect.y + '%',
    width: 100 * rect.w + '%',
    height: 100 * rect.h + '%',
  });
  find('#reset').textContent =
    rect === full ? 'Toàn khung' : phase === 'preview' ? 'Bỏ vùng chọn' : 'Đã khoanh vùng';
  find('#reset').disabled = rect === full || phase !== 'preview';
}
function point(e) {
  const box = frame.getBoundingClientRect();
  const clamp = (value) => Math.min(1, Math.max(0, value));
  return { x: clamp((e.clientX - box.left) / box.width), y: clamp((e.clientY - box.top) / box.height) };
}
frame.onpointerdown = (e) => {
  if (phase !== 'preview' || !e.isPrimary) return;
  drag = { ...point(e), id: e.pointerId, old: area, asset: editingAsset };
  frame.setPointerCapture(e.pointerId);
};
frame.onpointermove = (e) => {
  if (!drag || drag.id !== e.pointerId || phase !== 'preview') return;
  const { x, y } = point(e);
  const rect = {
    x: Math.min(x, drag.x),
    y: Math.min(y, drag.y),
    w: Math.abs(x - drag.x),
    h: Math.abs(y - drag.y),
  };
  if (drag.asset) {
    drag.rect = clipAsset(rect, area);
    paintAsset(drag.rect);
  } else selectArea(rect);
};
frame.onpointerup = frame.onpointercancel = (e) => {
  if (!drag || drag.id !== e.pointerId) return;
  if (drag.asset) {
    if (e.type !== 'pointercancel' && drag.rect) asset = drag.rect;
    drag = null;
    paintAsset(asset);
    assetMeter = createPlacementMeter(80, 60);
    assetCandidate = lastAsset = -Infinity;
    return;
  }
  const old = drag.old;
  drag = null;
  selectArea(area.w < 0.1 || area.h < 0.1 || e.type === 'pointercancel' ? old : area);
};
find('#reset').onclick = () => selectArea(full);
function chime() {
  if (!audio || audio.state !== 'running') return;
  const tone = audio.createOscillator(),
    gain = audio.createGain();
  tone.frequency.value = 820;
  gain.gain.setValueAtTime(0.12, audio.currentTime);
  gain.gain.exponentialRampToValueAtTime(0.001, audio.currentTime + 0.6);
  tone.connect(gain).connect(audio.destination);
  tone.start();
  tone.stop(audio.currentTime + 0.65);
}
// Enumerate only after permission. Device choices live in this tab and are never sent.
async function otherLens(track) {
  const active = track.getSettings?.() || {};
  let inputs;
  try {
    inputs = (await navigator.mediaDevices.enumerateDevices()).filter(d=>d.kind === 'videoinput');
  } catch { return null; }
  if (inputs.length < 2) return null;
  const index = inputs.findIndex(d=>d.deviceId && d.deviceId === active.deviceId);
  const next = index >= 0 ? inputs[(index+1) % inputs.length].deviceId : null;
  // Multi-lens phones can expose several rear IDs. Prefer the opposite facing.
  if ((inputs.length > 2 || !next) && ['environment','user'].includes(active.facingMode))
    return {facingMode: {exact: active.facingMode === 'environment' ? 'user' : 'environment'}, fallback:next};
  return next && next !== active.deviceId ? { deviceId: { exact: next } } : null;
}
async function acquireVideo(session, resume) {
  const pick = resume && deviceId ? {deviceId:{exact:deviceId}} : requestedLens || { facingMode: { ideal: 'environment' } };
  requestedLens = null;
  const {fallback,...constraint} = pick;
  const requestVideo = lens => navigator.mediaDevices.getUserMedia({
    audio:false,
    video:{...lens,width:{ideal:640},height:{ideal:480},frameRate:{ideal:15}},
  });
  let next;
  try { next = await requestVideo(constraint); }
  catch (error) {
    if (!fallback || error.name !== 'OverconstrainedError' || session !== epoch || document.hidden) throw error;
    next = await requestVideo({deviceId:{exact:fallback}});
  }
  if (session !== epoch || document.hidden) {
    next.getTracks().forEach((track) => track.stop());
    return;
  }
  stream = next;
  const track = stream.getVideoTracks()[0];
  if (!resume) {
    deviceId = track.getSettings?.().deviceId;
    const choice = await otherLens(track);
    if (session !== epoch || stream !== next) return;
    alternate = choice;
  }
  track.addEventListener('ended', () => {
    if (session === epoch && stream === next) stop('Camera bị ngắt. Mở lại để tiếp tục.');
  });
  video.srcObject = stream;
  await video.play();
  if (session !== epoch) return;
  if (video.requestVideoFrameCallback) {
    const onFrame = () => {
      if (session !== epoch || stream !== next) return;
      presented++;
      frameRequest = video.requestVideoFrameCallback(onFrame);
    };
    frameRequest = video.requestVideoFrameCallback(onFrame);
  }

  lastFrame = video.requestVideoFrameCallback ? presented : -Infinity;
  return track;
}
function waitForSignal(now) {
  if (power.value === 'event' && !night.hasSource())
    return stop('Mất nguồn kích hoạt. Kiểm tra micro hoặc chọn Cân bằng.');
  night.pause();
  scene?.reset();
  releaseVideo();
  setPhase('waiting');
  note('Camera nghỉ · Tiết kiệm pin');
  nextCheck =
    power.value === 'balanced' ? now + (night.health() === 'low_battery' ? 120000 : 60000) : Infinity;
  allowWakeAt = now + 3000;
  lastSend = -Infinity;
  monitorWait(now);
}
function monitorWait(now) {
  if (power.value === 'event' && !night.hasSource())
    return stop('Mất nguồn kích hoạt. Bật lại micro hoặc chọn Cân bằng.');
  if (now >= nextCheck) return wakeCamera('');
  const nextLabel = Number.isFinite(nextCheck)
    ? 'Kiểm tra sau ' + Math.ceil((nextCheck - now) / 1000) + ' giây'
    : 'Chỉ mở khi có tín hiệu';
  if (find('#next-check').textContent !== nextLabel) find('#next-check').textContent = nextLabel;
  night.poll(now);
  if (grant && !sending && now - lastSend >= 60000) {
    lastSend = now;
    send('heartbeat', epoch);
  }
}
async function wakeCamera(reason) {
  if (phase !== 'waiting' || document.hidden) return;
  const now = performance.now(),
    session = epoch;
  if (reason === 'Tiếng động lớn' && now < allowWakeAt) return;
  setPhase('waking');
  note(reason || 'Đang kiểm tra định kỳ');
  find('#next-check').textContent = reason || 'Kiểm tra định kỳ';
  wakeDeadline = now + 15000;
  try {
    const track = await acquireVideo(session, true);
    if (!track || epoch !== session) return;
    night.resume(track, reason);
    setPhase('armed');
    fitFrame();
    selectArea(area);
    lastFresh = performance.now();
    cap = lastFresh + 60000;
    closeAt = lastFresh + (reason ? 15000 : 10000);
    lastSend = -Infinity;
  } catch {
    if (epoch === session) stop('Máy không cho mở lại camera. Mở trang để cấp quyền hoặc chọn Liên tục.');
  }
}
find('#check-now').onclick = () => wakeCamera('Kiểm tra thủ công');
function tick(session) {
  if (session !== epoch || document.hidden) return;
  const now = performance.now();
  if (dashboard && (Date.now() >= Date.parse(grant.expiresAt) || sessionStorage.getItem('homesentinel-auth') !== grant.secret)) return revokeLink();
  const battery = night.batteryLabel();
  if (find('#watch-battery').textContent !== battery) find('#watch-battery').textContent = battery;
  if (phase === 'waiting') return monitorWait(now);
  if (phase === 'waking') {
    if (now > wakeDeadline) stop('Không mở lại được camera. Kiểm tra quyền camera.');
    return;
  }
  if (now - lastFresh > 5000) return stop('Camera không có khung hình mới. Hãy thử mở lại.');
  if (phase === 'armed' && now >= closeAt) return waitForSignal(now);
  // A media clock can keep ticking after incoming video stalls.
  const current = video.requestVideoFrameCallback ? presented : video.currentTime;
  if (video.readyState < 2 || current === lastFrame) return;
  lastFrame = current;
  lastFresh = now;
  if (drag) return;
  if (phase === 'countdown') {
    find('#countdown').textContent = Math.max(1, Math.ceil((countdownEnd - now) / 1000));
    if (now < countdownEnd) return;
    night.arm();
    if (pairing) {
      const {zone,secret} = pairing;
      pairing = null;
      if (sessionStorage.getItem('homesentinel-auth') !== secret) {
        find('#laptop-link').textContent = 'Phiên đã đổi · Chỉ canh tại máy';
      } else laptop = laptopLink(zone,secret,() => {
        if (session !== epoch || phase !== 'armed') return;
        note('Tín hiệu điện thoại · Kiểm tra khung hình');
        night.checkNow();
      },text => { find('#laptop-link').textContent = text; });
    }
    scene = createSceneWatch();
    lastFault = null;
    faultSent = lastAssetSent = -Infinity;
    note('Bắt đầu canh' + (asset ? ' · Có vùng tài sản' : ''));
    if (power.value === 'event' || (!fast && power.value === 'balanced')) {
      ctx.drawImage(video, 0, 0, 80, 60);
      scene.sample(ctx.getImageData(0, 0, 80, 60).data, now, night.stable(now));
      return waitForSignal(now);
    }
    cap = fast && !overnight ? now + 60000 : Infinity;
    closeAt = fast && !overnight ? now + 15000 : Infinity;
    setPhase('armed');
    selectArea(area);
  }
  ctx.drawImage(video, 0, 0, 80, 60);
  const pixels = ctx.getImageData(0, 0, 80, 60).data;
  const sample = measure(pixels, area);
  const { light } = sample;
  const moved = night.observe(sample, now, video, area);
  find('#light').textContent = { dark: 'Hơi tối', bright: 'Quá sáng', normal: 'Vừa đủ' }[light];
  if (asset) {
    const change = assetMeter(pixels, asset);
    if (change.moved && night.stable(now) && change.mean > 12 && change.mean < 240 && change.changed < 0.85) {
      if (now - assetCandidate <= 1500) lastAsset = now;
      assetCandidate = now;
    }
    assetBox.classList.toggle('hit', now - lastAsset < 2000);
  }
  if (moved) lastMove = now;
  const recent = now - lastMove < 2000;
  selection.classList.toggle('hit', recent);
  find('#activity').textContent = recent ? 'Đã thấy' : 'Đang chờ';
  if (phase === 'preview') {
    if (moved && (walkMask | sample.hitMask) !== walkMask) showWalk(walkMask | sample.hitMask);
    const missed = ['trái', 'giữa', 'phải'].filter((_, i) => !(walkMask & (1 << i)));
    statusLine.textContent =
      light === 'dark'
        ? 'Thử thêm ánh sáng hoặc chuyển góc máy.'
        : light === 'bright'
          ? 'Thử quay máy tránh nguồn sáng.'
          : Number.isFinite(lastMove)
            ? missed.length
              ? 'Thử đi qua phần ' + missed.join(', ') + '. Nếu vẫn chưa thấy, chỉnh lại góc máy.'
              : 'Đã thấy chuyển động ở cả ba phần của vùng chọn.'
            : '';
    return;
  }
  if (phase !== 'armed') return;
  const fault = scene.sample(pixels, now, night.stable(now));
  const inAsset = asset && now - lastAsset < 2000;
  if (moved || inAsset) closeAt = Math.min(cap, Math.max(closeAt, now + 15000));
  const person = night.personSeen() && now - seenAt >= 30000;
  const freshFault = fault && (fault !== lastFault || now - faultSent >= 60000);
  const freshAsset = inAsset && lastAsset > lastAssetSent && now - lastAssetSent >= 30000;
  if (person) seenAt = now;
  if (overnight && (person || freshFault)) {
    ringLaptop();
    laptop?.send(freshFault ? fault : 'person_seen');
  }
  if (freshFault) {
    lastFault = fault;
    faultSent = now;
    note(fault === 'camera_moved' ? 'Góc nhìn thay đổi' : 'Hình ảnh tối đen');
    capture(fault);
  } else if (freshAsset) {
    lastAssetSent = now;
    note('Chuyển động gần tài sản');
    capture('asset_motion');
  } else if (person) {
    note('AI phát hiện người trong vùng canh');
    capture('person_seen');
  } else if (moved && now - lastBeep >= 5000) {
    note('Phát hiện chuyển động');
    capture('motion_detected');
  }
  if ((moved || inAsset || freshFault) && now - lastBeep >= 5000) {
    lastBeep = now;
    night.silence();
    if (!overnight) chime();
    if (!grant) statusLine.textContent = (freshFault ? 'Kiểm tra camera lúc ' : 'Có chuyển động lúc ') + new Date().toLocaleTimeString('vi-VN');
  }
  const health = night.health();
  find('#badge').textContent =
    health === 'obstructed'
      ? 'Khung hình đen · Kiểm tra máy'
      : health === 'low_battery'
        ? 'Đang canh · Pin yếu'
        : 'Đang canh';
  if (fault)
    find('#badge').textContent =
      fault === 'camera_moved' ? 'Góc nhìn thay đổi · Kiểm tra máy' : 'Hình tối đen · Kiểm tra ống kính';
  else if (inAsset) find('#badge').textContent = 'Có chuyển động gần tài sản';
  if (!grant) return;
  if (freshFault) {
    send(fault, session);
    return;
  }
  if (person) send('person_seen',session);
  if (freshAsset) {
    lastMotionSent = lastSend = now;
    send('asset_motion', session);
    return;
  }
  if (person || sending) return;
  const motion = lastMove > lastMotionSent && now - lastMotionSent >= 30000 && now - lastMove < 10000;
  if (!motion && now - lastSend < 60000) return;
  lastSend = now;
  if (motion) lastMotionSent = now;
  send(motion ? 'motion_detected' : 'heartbeat', session);
}
async function openCamera() {
  if (phase !== 'off' || claiming || document.hidden) return;
  const session = ++epoch;
  statusLine.textContent = '';
  setPhase('opening');
  try {
    if (!navigator.mediaDevices?.getUserMedia)
      throw new Error('Cần trình duyệt hỗ trợ camera và kết nối HTTPS.');
    if (invitation) {
      claiming = true;
      try {
        await link();
      } finally {
        claiming = false;
      }
      if (session !== epoch || document.hidden) return;
    }
    if (!(await acquireVideo(session, false))) return;
    asset = null;
    paintAsset(null);
    editLayer(false);
    prepareNight();
    if (overnight) {
      album.lock();
      power.value = 'continuous';
      find('#night-ai').checked = true;
      find('#night-ai').onchange();

    }
    fast = false;
    setPhase('preview');
    fitFrame();
    selectArea(full);
    lastFresh = performance.now();
    lastFrame = lastSend = lastMotionSent = lastBeep = -Infinity;
    timer = setInterval(() => {
      try {
        tick(session);
      } catch {
        if (session === epoch) stop('Không đọc được hình ảnh. Hãy mở lại camera.');
      }
    }, 250);
  } catch (error) {
    if (session === epoch)
      stop(
        error.name === 'NotAllowedError'
          ? 'Cho phép dùng camera trong trình duyệt rồi thử lại.'
          : error.name === 'Error'
            ? error.message
            : 'Không thể mở camera. Hãy kiểm tra kết nối và thử lại.',
      );
  }
}
async function startNow() {
  if (phase !== 'off') return;
  const attempt = epoch + 1;
  await openCamera();
  if (attempt !== epoch || phase !== 'preview') return;
  fast = true;
  power.value = overnight ? 'continuous' : 'balanced';
  if (grant?.night) {
    find('#night-link').checked = true;
    find('#night-link').onchange();
  }
  if (!overnight) { find('#night-ai').checked = true; find('#night-ai').onchange(); }
  await find('#arm').onclick();
}
find('#protect').onclick = () => find('#preview-first').checked ? openCamera() : startNow();
find('#flip').onclick = () => {
  if (!alternate || find('#flip').hidden || !stream) return;
  const restart = fast && phase !== 'preview';
  const lens = alternate;
  stop();
  requestedLens = lens;
  return restart ? startNow() : openCamera();
};
find('#stop').onclick = () => stop();
find('#arm').onclick = async () => {
  if (phase !== 'preview' || drag) return;
  if (overnight && !album.active()) album.lock();
  if (power.value === 'event' && !night.hasSource()) {
    find('#night-settings').open = true;
    find('#night-info').textContent =
      'Hãy cho phép dùng micro hoặc bật cảm biến liên kết trước khi canh theo tín hiệu.';
    return;
  }
  const session = epoch;
  const attempt = ++armGeneration;
  watchLog.length = 0;
  seenAt = -Infinity;
  evidenceChoice();
  note('Chuẩn bị · ' + (proofEnabled ? 'Có lưu sự kiện' : 'Không lưu hình'));
  countdownEnd = performance.now() + 5000;
  setPhase('countdown');
  find('#countdown').textContent = '5';
  statusLine.textContent = '';
  if (find('#sound').checked) {
    try {
      audio = new (window.AudioContext || window.webkitAudioContext)();
      audio.resume().catch(() => {
        if (epoch === session) statusLine.textContent = 'Máy không bật được âm báo.';
      });
    } catch {
      statusLine.textContent = 'Máy không hỗ trợ âm báo.';
    }
  }
  const hint = find('#wake');
  hint.textContent = 'Hãy giữ màn hình sáng khi canh.';
  try {
    const lock = await navigator.wakeLock.request('screen');
    if (attempt !== armGeneration) {
      await lock.release();
      return;
    }
    wake = lock;
    hint.textContent = 'Đang giữ màn hình sáng.';
    lock.addEventListener('release', () => {
      if (wake === lock) hint.textContent = 'Máy đã ngừng giữ màn hình sáng.';
    });
  } catch {
    /* The manual keep-awake reminder stays visible. */
  }
};
if (!launchFromHome()) readInvitation();
window.addEventListener('hashchange', readInvitation);
window.addEventListener('resize', fitFrame);
video.addEventListener('resize', fitFrame);
document.addEventListener('visibilitychange', () => {
  if (document.hidden && phase === 'off') album?.lock();
  if (document.hidden && phase !== 'off') stop('Đã dừng vì trang bị ẩn. Mở camera để tiếp tục.');
});
window.addEventListener('pagehide', () => stop());
if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(() => {});
