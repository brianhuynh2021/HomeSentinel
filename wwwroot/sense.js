'use strict';
const $ = (selector) => document.querySelector(selector);
const homeTypes = { door_vibration: 'Cửa rung nhiều lần', vehicle_movement: 'Xe bị dịch chuyển' };
let stopSensorOnAuth;
const sensorBridge = (() => {
  let invitation = location.hash.slice(1),
    grant = null,
    wake = null,
    generation = 0,
    claiming = null;
  if (location.hash) history.replaceState(null, '', location.pathname);
  const start = $('#sensor-start'),
    zone = $('#sensor-zone');
  $('#sensor-panel').open = true;
  if (!invitation) {
    start.disabled = true;
    $('#sensor-status').textContent = 'Quét mã cảm biến mới từ mục Thêm điện thoại.';
  }
  async function send(action, secret, body) {
    if (!/^[a-f0-9]{64}$/i.test(secret)) throw new Error();
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 9000);
    try {
      const response = await fetch('/api/guard/quick-camera/' + action + '?sensor=1', {
        method: 'POST',
        headers: { Authorization: 'Camera ' + secret, 'Content-Type': 'application/json' },
        redirect: 'error',
        cache: 'no-store',
        credentials: 'omit',
        body: JSON.stringify(body),
        signal: controller.signal,
      });
      if (response.status === 401 || response.status === 403) {
        start.disabled = true;
        throw new Error('expired');
      }
      if (!response.ok) throw new Error();
      if (action === 'claim') return await response.json();
    } finally {
      clearTimeout(timeout);
    }
  }
  return {
    async connect() {
      const current = ++generation;
      if (!grant) {
        claiming ??= send('claim', invitation, {}).finally(() => {
          claiming = null;
        });
        grant = await claiming;
        invitation = '';
      }
      if (current !== generation) return;
      zone.value = grant.cameraId;
      start.textContent = 'Bật cảm biến';
      $('#mode').textContent =
        zone.selectedOptions[0].textContent + ' · Đến ' + new Date(grant.expiresAt).toLocaleString('vi-VN');
      navigator.wakeLock
        ?.request('screen')
        .then((lock) => {
          if (current === generation) wake = lock;
          else lock.release().catch(() => {});
        })
        .catch(() => {});
      return grant.cameraId;
    },
    signal(type) {
      return send('signal', grant.secret, { type });
    },
    stop() {
      generation++;
      wake?.release().catch(() => {});
      wake = null;
    },
  };
})();
