// Only draw the selected watch area. The recorder never sees camera or microphone tracks.
function incidentCapture() {
  const output = document.querySelector('#capture-state');
  let job, last = -Infinity, prior = 0;
  const priority = { motion_detected: 1, person_seen: 2, asset_motion: 3, camera_moved: 4, camera_obstructed: 4 };
  function cancel() {
    job?.abort();
    job = null;
    last = -Infinity;
    prior = 0;
    output.textContent = '';
  }
  function record(canvas, paint, signal) {
    if (!canvas.captureStream || !window.MediaRecorder) return Promise.resolve(null);
    return new Promise(resolve => {
      let stream, recorder, interval, timeout, watchdog, done = false, bytes = 0;
      const chunks = [];
      function finish(clip) {
        if (done) return;
        done = true;
        clearInterval(interval);
        clearTimeout(timeout);
        clearTimeout(watchdog);
        signal.removeEventListener('abort', abort);
        stream?.getTracks().forEach(t => t.stop());
        resolve(clip);
      }
      const abort = () => finish(null);
      try {
        const mimeType = ['video/webm', 'video/mp4'].find(type => MediaRecorder.isTypeSupported(type));
        if (!mimeType) return finish(null);
        stream = canvas.captureStream(8);
        recorder = new MediaRecorder(stream, { mimeType, videoBitsPerSecond: 440000 });
        recorder.onerror = abort;
        recorder.ondataavailable = e => {
          if ((bytes += e.data.size) > 790000) return abort();
          chunks.push(e.data);
        };
        recorder.onstop = () => finish(bytes ? new Blob(chunks, { type: mimeType }) : null);
        signal.addEventListener('abort', abort, { once: true });
        recorder.start(500);
        interval = setInterval(() => { try { paint(); } catch { abort(); } }, 125);
        timeout = setTimeout(() => { if (recorder.state === 'recording') recorder.stop(); }, 5000);
        watchdog = setTimeout(abort, 6500);
      } catch { abort(); }
    });
  }
  async function save(video, area, reason, upload, note, photoOnly = false) {
    const now = performance.now(), rank = priority[reason];
    if (job) {
      // A person or an asset can be confirmed while recording an initial motion.
      if (rank > prior && !job.uploading) {
        job.reason = reason;
        prior = rank;
      }
      return;
    }
    if (now - last < 30000 && prior >= rank) return;
    last = now;
    prior = rank;
    const current = job = new AbortController();
    current.reason = reason;
    const { signal } = current;
    const canvas = document.createElement('canvas');
    try {
      const w = video.videoWidth, h = video.videoHeight;
      const scale = Math.min(1, 640 / Math.max(area.w * w, area.h * h));
      canvas.width = Math.max(2, 2 * Math.floor(area.w * w * scale / 2));
      canvas.height = Math.max(2, 2 * Math.floor(area.h * h * scale / 2));
      const ctx = canvas.getContext('2d');
      const paint = () => ctx.drawImage(video, w * area.x, h * area.y, w * area.w, h * area.h, 0, 0, canvas.width, canvas.height);
      paint();
      output.textContent = 'Đang chụp vùng canh…';
      const photo = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', 0.76));
      if (signal.aborted) return;
      if (!photo || photo.size > 200000) throw new Error();
      output.textContent = photoOnly ? 'Đang mã hóa ảnh…' : 'Đang lưu sự kiện · Tối đa 5 giây hình ảnh';
      const clip = photoOnly ? null : await record(canvas, paint, signal);
      if (signal.aborted) return;
      current.uploading = true;
      const result = await upload(photo, clip, signal, current.reason);
      if (signal.aborted) return;
      if (!result.ok) throw new Error();
      note(clip ? 'Đã lưu ảnh và clip' : 'Đã lưu ảnh');
      output.textContent = result.info || 'Xem lại trong Cảnh báo → Ảnh và clip sự kiện.';
    } catch {
      if (!signal.aborted) output.textContent = photoOnly ? 'Không lưu được ảnh. Kiểm tra dung lượng máy.' : 'Chưa xác nhận lưu được sự kiện. Kiểm tra mạng và quyền gửi.';
    } finally {
      canvas.width = 0;
      if (job === current) job = null;
    }
  }
  return { cancel, save };
}
