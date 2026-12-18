// Private media is fetched on demand only. Never retry a read or write under a new identity.
(() => {
  const panel = $('#evidence'), list = $('#proof-list'), info = $('#proof-state');
  const token = () => sessionStorage.getItem('homesentinel-auth');
  let session = null, version = 0;
  const urls = new Set();
  const reasons = {
    motion_detected: 'Chuyển động', asset_motion: 'Chuyển động gần tài sản',
    camera_obstructed: 'Hình tối đen', camera_moved: 'Góc nhìn thay đổi', person_seen: 'Phát hiện người'
  };
  const zones = { front: 'Sân trước', gate: 'Cổng và trước nhà', back: 'Sau nhà' };
  function clear() {
    version++;
    list.replaceChildren();
    info.textContent = '';
    for (const url of urls) URL.revokeObjectURL(url);
    urls.clear();
  }
  const laptop = $('#overnight'), mac = $('#mac-pair'), code = $('#mac-secret');
  let expiryTimer, revision = 0;
  function clearCode() {
    revision++;
    clearTimeout(expiryTimer);
    code.hidden = true;
    code.value = $('#mac-status').textContent = '';
  }
  function laptopOptions() {
    const owner = currentRole === 'owner' && session && token() === session;
    mac.hidden = !owner;
    $('#album-link').hidden = !laptop.checked;
    $('#share-choice').hidden = !owner || !laptop.checked;
    $('#proof-choice').hidden = !owner || laptop.checked || $('#protect-now').hidden;
    $('#guard-placeholder p').textContent = laptop.checked ? 'Canh đêm trên laptop · Giữ tab hiển thị' : 'Máy bắt đầu canh sau 5 giây.';
  }
  laptop.onchange = laptopOptions;
  mac.ontoggle = () => { if (!mac.open) clearCode(); };
  code.onclick = () => code.select();
  async function manageLaptop(action) {
    clearCode();
    const seq = revision;
    if (!session || session !== token()) return;
    try {
      const response = await fetch('/api/guard/quick-camera/zones/' + group.value + '/' + action + '?laptop=1', {
        method:'POST', headers:authHeaders(), cache:'no-store', redirect:'error'
      });
      if (!response.ok) throw new Error();
      const result = action === 'invite' ? await response.json() : null;
      if (seq !== revision || session !== token()) return;
      if (result) {
        code.hidden = false;
        code.value = result.secret;
        code.select();
        expiryTimer = setTimeout(clearCode, 300000);
      }
      $('#mac-status').textContent = result ? 'Sao chép mã trong 5 phút. Không chia sẻ mã này.' : 'Đã thu hồi mã và phiên laptop của nhóm.';
    } catch {
      if (seq === revision) $('#mac-status').textContent = 'Không kết nối được. Kiểm tra phiên đăng nhập.';
    }
  }
  $('#mac-code').onclick = () => manageLaptop('invite');
  $('#mac-revoke').onclick = () => manageLaptop('revoke');
  function reset() {
    clearCode();
    mac.hidden = $('#share-choice').hidden = true;
    $('#share-laptop').checked = false;
    clear();
    panel.open = false;
    panel.hidden = $('#proof-choice').hidden = true;
    $('#save-proof').checked = false;
    session = null;
  }
  function sync() {
    if (session !== token()) { reset(); loadGroup(); }
    if (currentRole !== 'owner' || !token()) return;
    session = token();
    panel.hidden = false;
    laptopOptions();
  }
  function valid(seq) { return seq === version && session && session === token() && panel.open; }
  async function request(path, method = 'GET') {
    const res = await fetch('/api/guard/evidence' + path, {
      headers: authHeaders(), cache: 'no-store', redirect: 'error', method
    });
    if (!res.ok) throw new Error(res.status === 401 ? 'Đăng nhập lại để xem.' : 'Không tải được. Hãy làm mới danh sách.');
    return res;
  }
  function row(entry, seq) {
    const article = document.createElement('article');
    const title = document.createElement('strong'), detail = document.createElement('p');
    title.textContent = reasons[entry.reason] || 'Hoạt động';
    detail.textContent = (zones[entry.camera] || entry.camera) + ' · ' + new Date(entry.createdAt).toLocaleString('vi-VN');
    const buttons = document.createElement('div'), player = document.createElement('div');
    let previous, step = 0;
    function button(text, action) {
      const btn = document.createElement('button');
      btn.className = 'secondary';
      btn.textContent = text;
      btn.onclick = async () => {
        if (!valid(seq)) return;
        btn.disabled = true;
        try { await action(); }
        catch (err) { if (valid(seq)) info.textContent = err.message; }
        finally { btn.disabled = false; }
      };
      buttons.append(btn);
    }
    async function view(part) {
      const click = ++step;
      const blob = await (await request('/' + entry.id + '/' + part)).blob();
      if (!valid(seq) || click !== step) return;
      const media = document.createElement(part === 'photo' ? 'img' : 'video');
      if (previous) { URL.revokeObjectURL(previous); urls.delete(previous); }
      media.src = previous = URL.createObjectURL(blob);
      urls.add(previous);
      media.onerror = () => { if (valid(seq) && click === step) info.textContent = 'Máy không đọc được tệp này. Thử xem ảnh.'; };
      if (part === 'clip') { media.controls = true; media.playsInline = true; media.muted = true; }
      else media.alt = title.textContent;
      player.replaceChildren(media);
    }
    button('Xem ảnh', () => view('photo'));
    if (entry.hasClip) button('Xem clip', () => view('clip'));
    button('Xóa', async () => {
      if (!confirm('Xóa ảnh và clip của sự kiện này khỏi máy chủ?')) return;
      await request('/' + entry.id, 'DELETE');
      if (valid(seq)) await load();
    });
    article.append(title, detail, buttons, player);
    return article;
  }
  async function load() {
    clear();
    const seq = version;
    if (!valid(seq)) return;
    info.textContent = 'Đang tải…';
    try {
      const rows = await (await request('/')).json();
      if (!valid(seq)) return;
      info.textContent = rows.length ? '' : 'Chưa có bản lưu. Chọn lưu ảnh và clip trước khi bật bảo vệ.';
      list.replaceChildren(...rows.map(entry => row(entry, seq)));
    } catch (err) { if (valid(seq)) info.textContent = err.message; }
  }
  panel.ontoggle = load;
  $('#proof-reload').onclick = load;
  window.addEventListener('pagehide', reset);
  setInterval(() => {
    if (session && Date.now() >= Date.parse(JSON.parse(sessionStorage.getItem('homesentinel-user') || 'null')?.expiresAt)) reset();
  }, 5000);
  window.addEventListener('pageshow', sync);
  window.proofs = { reset, sync };

  // An external URL must never be able to start a previously permitted camera.
  function launch(auto) {
    if (guardArmed || guardStarting || guardScheduleEnabled || phoneStream || cameraStarting ||
        scheduleEnabled || !$('#sensor-stop').hidden) {
      guardStatus('Hãy dừng chế độ canh hoặc lịch hiện tại trước khi chuyển camera.');
      return;
    }
    const share = laptop.checked && $('#share-laptop').checked && currentRole === 'owner';
    const local = laptop.checked || currentRole !== 'owner';
    if ((!local || share) && (!session || token() !== session)) {
      guardStatus('Phiên đã hết. Hãy đăng nhập lại để canh và gửi cảnh báo.');
      return;
    }
    if(!window.isSecureContext || !crypto.randomUUID) {
      guardStatus('Mở HomeSentinel bằng HTTPS hoặc localhost để dùng camera.');
      return;
    }
    const nonce = crypto.randomUUID();
    const plan = { nonce, auto, local, overnight:laptop.checked, share, zone: $('#guard-zone').value, evidence: $('#save-proof').checked, time: Date.now() };
    sessionStorage.setItem('hs-protect', JSON.stringify(plan));
    location.assign('/camera.html#protect.' + nonce);
  }
  $('#protect-now').onclick = () => launch(!$('#setup-first').checked);
  const group=$('#guard-zone');
  function groupKey() {
    const user=JSON.parse(sessionStorage.getItem('homesentinel-user') || 'null');
    return 'hs-camera-group:'+(user?.tenantId || '');
  }
  function loadGroup() {
    const id=sessionStorage.getItem(groupKey());
    group.value=['front','gate','back'].includes(id) ? id : 'front';
  }
  group.addEventListener('change',clearCode);
  loadGroup();
  sync();
  laptopOptions();
  group.addEventListener('change',()=>sessionStorage.setItem(groupKey(),group.value));
})();
