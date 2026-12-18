// The native permission prompt must be launched directly by the user's button press.
(() => {
  const panel = $('#sensor-panel'), mode = $('#sensor-mode'), zone = $('#sensor-zone');
  const status = $('#sensor-status'), result = $('#sensor-result'), meter = $('#sensor-level');
  const start = $('#sensor-start'), stop = $('#sensor-stop');
  const bridge=typeof sensorBridge==='undefined'?null:sensorBridge;
  let active = null;

  function finish(message) {
    if (!active) return;
    bridge?.stop();
    clearInterval(active.timer);
    window.removeEventListener('devicemotion', active.read);
    active = null;
    start.hidden = mode.disabled = zone.disabled = false;
    stop.hidden = true;
    meter.value = 0;
    status.textContent = message;
  }

  async function report(session) {
    const sequence = ++session.sequence;
    result.textContent = 'Phát hiện tác động. Đang gửi sự kiện…';
    const event = {cameraId: session.zone, type: session.mode === 'door' ? 'door_vibration' : 'vehicle_movement'};
    try {
      if(bridge)await bridge.signal(event.type);
      else await post('/api/guard/night/sensor', event);
      if (active !== session || sequence !== session.sequence) return;
      result.textContent = homeTypes[event.type] + ' · Đã gửi lúc ' + new Date().toLocaleTimeString('vi-VN');
    } catch(error) {
      if(active===session&&error.message==='expired')return finish('Quyền đã hết. Quét mã cảm biến mới.');
      if (active === session && sequence === session.sequence) result.textContent = 'Có tác động nhưng chưa xác nhận được máy chủ đã nhận. Kiểm tra kết nối.';
    }
  }

  start.onclick = async () => {
    if (active || !panel.open || document.hidden) return;
    result.textContent = '';
    if (!bridge && (authSuspended || !['owner','member'].includes(currentRole) || !sessionStorage.getItem('homesentinel-auth'))) {
      status.textContent = 'Hãy đăng nhập bằng tài khoản chủ nhà hoặc thành viên.';
      return;
    }
    if (!window.isSecureContext || !window.DeviceMotionEvent) {
      status.textContent = 'Cần trang HTTPS và điện thoại có hỗ trợ cảm biến chuyển động.';
      return;
    }
    const session = {mode:mode.value, zone:zone.value, sequence:0};
    active = session;
    start.hidden = mode.disabled = zone.disabled = true;
    stop.hidden = false;
    status.textContent = 'Đang chờ quyền truy cập cảm biến…';
    try {
      if (typeof DeviceMotionEvent.requestPermission === 'function' &&
          await DeviceMotionEvent.requestPermission() !== 'granted') throw new Error();
    } catch {
      if (active === session) finish('Chưa được cấp quyền. Cho phép truy cập chuyển động rồi thử lại.');
      return;
    }
    if(active===session&&bridge){
      status.textContent='Đang liên kết cảm biến…';
      try{session.zone=await bridge.connect();}
      catch(error){
        if(active===session)finish(error.message==='expired'?'Mã hết hạn hoặc đã sử dụng. Quét mã mới.':'Không liên kết được. Kiểm tra mạng và thử lại.');
        return;
      }
    }
    if (active !== session) return;
    if (!panel.open || document.hidden) return finish('Đã dừng khi ẩn cảm biến.');
    const detector = createVibrationDetector(session.mode);
    const started = performance.now();
    let lastSample = started, lastPaint = -Infinity, ready = false;
    status.textContent = 'Giữ máy đứng yên trong 3 giây để đo mức rung nền…';
    let nextReady=0;
    session.read = event => {
      if (active !== session || document.hidden || !panel.open) return;
      const now = performance.now();
      const sample = detector.sample(event.accelerationIncludingGravity, now);
      if (!sample) return;
      lastSample = now;
      if (!sample.ready) return;
      if (!ready) {
        ready = true;
        status.textContent = 'Đang theo dõi · ' + zone.selectedOptions[0].textContent;
      }
      if(bridge&&now>=nextReady){
        nextReady=now+60000;
        bridge.signal('sensor_ready').then(()=>{
          if(active===session)status.textContent='Đang theo dõi · '+zone.selectedOptions[0].textContent;
        }).catch(error=>{
          if(active!==session)return;
          if(error.message==='expired')finish('Quyền đã hết. Quét mã cảm biến mới.');
          else status.textContent='Mất kết nối. Đang đo tại chỗ.';
        });
      }
      if (now - lastPaint >= 150 || sample.triggered) {
        lastPaint = now;
        meter.value = Math.min(1, sample.level / sample.threshold);
      }
      if (sample.triggered) report(session);
    };
    window.addEventListener('devicemotion', session.read);
    session.timer = setInterval(() => {
      if (active !== session) return;
      const now = performance.now();
      if (now - lastSample > 5000) finish('Đã dừng vì không nhận được dữ liệu cảm biến. Kiểm tra quyền và thiết bị.');
      else if (!ready && now - started > 15000) finish('Không đo được mức nền. Cố định máy rồi thử lại.');
    }, 1000);
  };
  stop.onclick = () => finish('Đã tắt cảm biến.');
  panel.addEventListener('toggle', () => { if (!panel.open) finish('Đã tắt khi đóng mục cảm biến.'); });
  document.addEventListener('visibilitychange', () => { if (document.hidden) finish('Đã tắt khi ẩn trang. Bật lại để tiếp tục.'); });
  window.addEventListener('pagehide', () => finish('Đã dừng cảm biến.'));
  stopSensorOnAuth = () => finish('Phiên đã hết. Đăng nhập và bật lại cảm biến.');
})();
