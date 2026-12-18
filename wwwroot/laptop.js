'use strict';
// No owner token is used for polling. Losing the link must not disarm the webcam.
function laptopLink(zone, owner, onPulse, status) {
  const root = '/api/guard/quick-camera/';
  let secret, lastPulse, timer, closed = false, pending = false;
  const controller = new AbortController();
  async function post(path, authorization, type) {
    const request = new AbortController();
    const cancel = () => request.abort();
    controller.signal.addEventListener('abort', cancel);
    const timeout = setTimeout(cancel, 5000);
    try {
      const response = await fetch(root + path + '?laptop=1', {
        signal: request.signal, method:'POST', cache:'no-store', credentials:'omit', redirect:'error',
        headers:{ Authorization:authorization, 'Content-Type':'application/json' },
        body: type ? JSON.stringify({ type }) : undefined
      });
      if (!response.ok) throw new Error(String(response.status));
      return await response.json();
    } finally {
      clearTimeout(timeout);
      controller.signal.removeEventListener('abort', cancel);
    }
  }
  function close() {
    closed = true;
    clearInterval(timer);
    controller.abort();
    secret = null;
  }
  async function send(type) {
    if (closed || !secret || (pending && type === 'poll')) return;
    if (type === 'poll') pending = true;
    try {
      const data = await post('signal','Camera ' + secret,type);
      if (closed) return;
      status('Đã liên kết · Chỉ chia sẻ tín hiệu');
      if (data.pulse && lastPulse !== data.pulse) {
        lastPulse = data.pulse;
        onPulse();
      }
    } catch (err) {
      if (closed) return;
      if (err.message === '401' || err.message === '403') {
        close();
        status('Đã hết quyền liên kết · Vẫn canh tại máy');
      } else status('Lỗi kết nối · Vẫn canh tại máy');
    } finally { if (type === 'poll') pending = false; }
  }
  (async () => {
    status('Đang liên kết với nhà…');
    const invite = await post('zones/' + zone + '/invite','Bearer ' + owner);
    owner = null;
    if (closed) return;
    const session = await post('claim','Camera ' + invite.secret);
    if (closed) return;
    secret = session.secret;
    timer = setInterval(() => send('poll'),3000);
    send('poll');
  })().catch(() => {
    if (!closed) status('Chưa ghép được · Vẫn canh tại máy');
    close();
  });
  return { close, send };
}

// Encrypted JPEGs only. Each recording session gets a random salt. No login,
// passphrase, plaintext or decryption key is written to persistent storage.
function laptopAlbum(onChange) {
  const el = id => document.getElementById(id);
  const info = el('album-info'), input = el('album-key'), list = el('album-list');
  const urls = new Set(), encoder = new TextEncoder();
  let key, salt, revision = 0;
  async function derive(password, salt) {
    const base = await crypto.subtle.importKey('raw',encoder.encode(password),'PBKDF2',false,['deriveKey']);
    return crypto.subtle.deriveKey({name:'PBKDF2',hash:'SHA-256',iterations:600000,salt},base,
      {name:'AES-GCM',length:256},false,['encrypt','decrypt']);
  }
  function records(entry, remove) {
    return new Promise((resolve,reject) => {
      const request = indexedDB.open('homesentinel-laptop',1);
      request.onupgradeneeded = () => request.result.createObjectStore('photos',{keyPath:'time'});
      request.onerror = reject;
      request.onsuccess = () => {
        const db = request.result, tx = db.transaction('photos','readwrite'), store = tx.objectStore('photos');
        let kept = [];
        tx.onabort = reject;
        tx.oncomplete = () => resolve(kept);
        if (remove) store.delete(remove);
        if (entry) store.add(entry);
        const all = store.getAll();
        all.onsuccess = () => {
          for (const row of all.result.reverse()) {
            if (Date.now() - row.time >= 86400000 || kept.length >= 12) store.delete(row.time);
            else kept.push(row);
          }
        };
        db.close();
      };
    });
  }
  function clear() {
    revision++;
    input.value = '';
    list.replaceChildren();
    urls.forEach(url => URL.revokeObjectURL(url));
    urls.clear();
    info.textContent = '';
  }
  function lock() {
    clear();
    key = null;
    input.hidden = false;
    el('album-save').textContent = 'Bật lưu ảnh';
    el('album-open').hidden = false;
    onChange(false);
  }
  function password() {
    const value = input.value;
    clear();
    if (value.length < 10) { info.textContent = 'Cần ít nhất 10 ký tự.'; return null; }
    return value;
  }
  el('album-save').onclick = async () => {
    if (key) { lock(); return; }
    const value = password();
    if (!value) return;
    const seq = revision;
    try {
      await records();
      const nextSalt = crypto.getRandomValues(new Uint8Array(16));
      const result = await derive(value,nextSalt);
      if (seq !== revision) return;
      salt = nextSalt;
      key = result;
      input.hidden = el('album-open').hidden = true;
      el('album-save').textContent = 'Ngừng lưu ảnh';
      info.textContent = 'Đang lưu ảnh sự kiện tại máy. Dừng canh để xem lại.';
      onChange(true);
    } catch { if (seq === revision) info.textContent = 'Chưa mở được bộ nhớ trình duyệt.'; }
  };
  el('album-open').onclick = async () => {
    const value = password();
    if (!value) return;
    const seq = revision, keys = new Map();
    info.textContent = 'Đang mở ảnh…';
    try {
      const rows = await records();
      for (const row of rows) {
        if (seq !== revision) return;
        const id = String(row.salt);
        if (!keys.has(id)) keys.set(id,await derive(value,row.salt));
        let bytes;
        try {
          bytes = await crypto.subtle.decrypt({name:'AES-GCM',iv:row.iv,additionalData:encoder.encode(row.time)},keys.get(id),row.data);
        } catch { continue; }
        if (seq !== revision) return;
        const image = document.createElement('img'), button = document.createElement('button');
        image.src = URL.createObjectURL(new Blob([bytes],{type:'image/jpeg'}));
        urls.add(image.src);
        image.dataset.time = row.time;
        image.alt = 'Ảnh sự kiện';
        button.textContent = 'Xóa ảnh · ' + new Date(row.time).toLocaleString('vi-VN');
        button.onclick = async () => {
          if (!confirm('Xóa ảnh này trên laptop?')) return;
          try {
            await records(null,row.time);
            URL.revokeObjectURL(image.src);
            image.remove();
            button.remove();
          } catch { info.textContent = 'Chưa xóa được ảnh.'; }
        };
        list.append(image,button);
      }
      if (seq === revision) info.textContent = list.childElementCount ? 'Đóng mục này để ẩn ảnh.' : 'Không có ảnh còn hạn với mật khẩu này.';
    } catch { if (seq === revision) info.textContent = 'Không thể đọc kho ảnh.'; }
  };
  el('local-photos').ontoggle = () => { if (!el('local-photos').open) clear(); };
  async function save(photo, clip, signal) {
    const active = key, time = Date.now(), iv = crypto.getRandomValues(new Uint8Array(12));
    const data = await crypto.subtle.encrypt({name:'AES-GCM',iv,additionalData:encoder.encode(time)},active,await photo.arrayBuffer());
    if (signal.aborted || key !== active) return {ok:false};
    await records({data,iv,salt,time});
    return {ok:true,info:'Đã mã hóa ảnh trên laptop.'};
  }
  const prune = () => records().then(rows => {
    const valid = new Set(rows.map(row => String(row.time)));
    for (const image of list.querySelectorAll('img')) {
      if (!valid.has(image.dataset.time)) { clear(); break; }
    }
  }).catch(() => {});
  prune();
  setInterval(prune,300000);
  return { lock, save, active:() => !!key };
}
