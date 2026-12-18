(() => {
  const panel = $('#android-guard-panel');
  let generation = 0, expires = 0, timer = null, pairedCamera = null, statusSequence = 0, pairingBusy = false;
  const names = {front:'Sân trước',gate:'Cổng và trước nhà',back:'Sau nhà'};
  const message = value => { $('#android-pair-status').textContent = value; };
  const clearQr = () => {
    generation++; expires = 0;
    $('#android-pair-qr').replaceChildren(); $('#android-pair-qr').hidden = true;
    $('#android-cancel-pair').hidden = true;
  };
  if (location.protocol === 'https:') $('#android-server').value = location.origin;
  async function refresh() {
    if (document.hidden || !panel.open) return;
    const sequence = ++statusSequence;
    $('#android-pair').disabled = currentRole !== 'owner' || pairingBusy;
    $('#android-revoke').disabled = currentRole !== 'owner' || pairingBusy;
    try {
      const devices = await api('/api/guard/devices');
      if (!panel.open || sequence !== statusSequence) return;
      $('#android-pair').disabled = currentRole !== 'owner' || pairingBusy;
      $('#android-revoke').disabled = currentRole !== 'owner' || pairingBusy;
      $('#android-device-status').textContent = devices.length ? devices.map(device => {
        const state = device.state === 'waiting'
          ? (device.online ? 'Đang chờ tín hiệu · Camera đã tắt' : 'Mất kết nối khi chờ')
          : device.online ? 'Đang canh · có khung hình mới' : device.state === 'watching' ? 'Mất trạng thái hoặc khung hình mới' : ({stopped:'Đã dừng',error:'Camera gặp lỗi',unreported:'Chưa nhận trạng thái từ app'})[device.state] || 'Chưa xác định';
        const seen = device.lastSeen ? ' · báo lúc ' + new Date(device.lastSeen).toLocaleTimeString('vi-VN') : '';
        const reserve = !device.online || device.reserveMinutes == null ? ''
          : device.batteryPercent <= 20 ? ' · Pin yếu, cần sạc'
          : ' · khoảng ' + device.reserveMinutes + ' phút tới 20%';
        return `${names[device.cameraId] || device.cameraId}: ${state}${seen}${device.batteryPercent == null ? '' : ' · pin ' + device.batteryPercent + '%'}${reserve} · đèn báo lần cuối ${device.torch ? 'bật' : 'tắt'}`;
      }).join('\n') : 'Chưa có điện thoại được ghép nối.';
      $('#android-device-status').style.whiteSpace = 'pre-line';
    } catch (error) { if (panel.open && sequence === statusSequence) $('#android-device-status').textContent = 'Không tải được trạng thái mới: ' + error.message; }
  }
  async function cancelPair() {
    const camera = pairedCamera; pairedCamera = null; clearQr();
    if (camera) await api('/api/guard/devices/' + camera + '/pairing', {method:'DELETE'});
  }
  $('#android-pair').onclick = async () => {
    if (pairingBusy) return;
    pairingBusy = true;
    const button = $('#android-pair'); button.disabled = true;
    try {
      if (currentRole !== 'owner') throw new Error('Chỉ chủ nhà được ghép nối.');
      const server = new URL($('#android-server').value.trim());
      if (server.protocol !== 'https:' || server.username || server.password || server.search || server.hash || server.pathname !== '/') throw new Error('Nhập địa chỉ gốc HTTPS, ví dụ https://192.168.1.10:8443.');
      if (['localhost','127.0.0.1','[::1]'].includes(server.hostname)) throw new Error('Điện thoại cần địa chỉ LAN của máy chủ, không dùng localhost.');
      await cancelPair(); const version = generation;
      const camera = $('#android-zone').value;
      const pairing = await post('/api/guard/devices/' + camera + '/pairing');
      pairedCamera = camera;
      if (version !== generation || !panel.open) { await cancelPair(); return; }
      const link = 'homesentinel://pair?' + new URLSearchParams({server:server.origin,camera,code:pairing.code});
      const qr = qrcode(0, 'M'); qr.addData(link); qr.make();
      // Only the locally generated QR SVG is inserted; server strings never enter HTML.
      $('#android-pair-qr').innerHTML = qr.createSvgTag({cellSize:4,margin:4,scalable:true});
      $('#android-pair-qr').hidden = false; $('#android-cancel-pair').hidden = false;
      expires = Date.parse(pairing.expiresAt);
      message('Quét bằng HomeSentinel Guard. Mã chỉ dùng một lần, hết hạn sau 5 phút. Điện thoại phải tin cậy chứng chỉ HTTPS của máy chủ.');
    } catch (error) { clearQr(); message(error.message || 'Không tạo được mã ghép nối.'); }
    finally { pairingBusy = false; button.disabled = currentRole !== 'owner'; }
  };
  $('#android-cancel-pair').onclick = async () => { try { await cancelPair(); message('Đã hủy mã ghép nối.'); } catch (error) { message('Không xác nhận được việc hủy mã: ' + error.message); } };
  $('#android-revoke').onclick = async () => {
    if (currentRole !== 'owner' || pairingBusy) return;
    const camera = $('#android-zone').value;
    if (!confirm('Thu hồi điện thoại ở ' + names[camera] + '? Điện thoại sẽ cần ghép nối lại.')) return;
    try {
      await cancelPair(); await api('/api/guard/devices/' + camera + '/token', {method:'DELETE'});
      message('Đã thu hồi thiết bị. App sẽ dừng khi nhận được phản hồi thu hồi.'); await refresh();
    } catch (error) { message(error.message); }
  };
  $('#android-refresh').onclick = refresh;
  panel.addEventListener('toggle', () => {
    if (panel.open) { refresh(); timer = setInterval(() => { if (expires && Date.now() >= expires) { clearQr(); message('Mã đã hết hạn. Hãy tạo mã mới.'); } refresh(); }, 15000); }
    else { if (timer) clearInterval(timer); timer = null; cancelPair().catch(() => {}); }
  });
  document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
})();
