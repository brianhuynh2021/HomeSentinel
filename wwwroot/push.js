// Registration is per browser, user and household. Never reattach a browser to
// a different signed-in household without an explicit user action.
(() => {
  const enable = $('#push-enable'),
    test = $('#push-test'),
    info = $('#push-info');
  let active = false,
    busy = false,
    generation = 0,
    identity = null;
  const token = () => sessionStorage.getItem('homesentinel-auth');
  const available = () =>
    window.isSecureContext &&
    'serviceWorker' in navigator &&
    'PushManager' in window &&
    'Notification' in window;
  function show(on, text) {
    active = on;
    enable.disabled = busy;
    enable.textContent = on ? 'Tắt thông báo đẩy' : 'Bật thông báo đẩy';
    test.hidden = !on;
    test.disabled = busy;
    info.textContent = text;
  }
  const tip = 'Chỉ hiện mức cảnh báo trên màn hình khóa. Thử trên điện thoại chính trước khi dùng.';
  async function load() {
    if (!token() || identity === token() || busy) return;
    identity = token();
    const seq = ++generation;
    show(false, tip);
    if (!available()) {
      show(
        false,
        'Cần HTTPS và trình duyệt hỗ trợ Web Push. Trên iPhone, thêm trang vào Màn hình chính rồi mở từ biểu tượng.',
      );
      enable.disabled = true;
      return;
    }
    try {
      enable.disabled = true;
      const { publicKey } = await api('/api/guard/push/key');
      if (seq !== generation || identity !== token()) return;
      if (!publicKey) {
        show(false, 'Máy chủ chưa cấu hình Web Push. Bạn vẫn có thể bật báo khi mở trang.');
        enable.disabled = true;
        return;
      }
      const reg = await navigator.serviceWorker.ready;
      const sub = await reg.pushManager.getSubscription();
      if (seq !== generation || identity !== token()) return;
      if (!sub) return show(false, tip);
      const { active: enabled } = await post('/api/guard/push/status', { endpoint: sub.endpoint });
      if (seq === generation && identity === token())
        show(enabled, enabled ? 'Đã đăng ký trên máy này. Gửi thử để kiểm tra.' : tip);
    } catch {
      if (seq === generation) show(false, 'Chưa kiểm tra được đăng ký thông báo.');
    }
  }
  function decode(key) {
    const bytes = atob(key.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat((4 - (key.length % 4)) % 4));
    return Uint8Array.from(bytes, (c) => c.charCodeAt(0));
  }
  async function disable() {
    if (!available()) return;
    const auth = token();
    const reg = await navigator.serviceWorker.getRegistration();
    const sub = await reg?.pushManager.getSubscription();
    if (!sub) return;
    const endpoint = sub.endpoint;
    const local = await sub.unsubscribe();
    if (auth) {
      const result = await fetch('/api/guard/push/remove', {
        method: 'POST',
        headers: { Authorization: 'Bearer ' + auth, 'Content-Type': 'application/json' },
        body: JSON.stringify({ endpoint }),
        keepalive: true,
        signal: AbortSignal.timeout(4000),
      });
      if (!local && !result.ok) throw new Error('Chưa tắt được thông báo. Kiểm tra quyền trình duyệt.');
    }
  }
  async function change(tryOnly) {
    if (busy || enable.disabled || !available()) return;
    const seq = ++generation,
      auth = token();
    const current = () => seq === generation && token() === auth;
    if (!auth) return show(false, 'Đăng nhập trước khi đăng ký.');
    busy = true;
    show(active, 'Đang kiểm tra…');
    try {
      if (active && !tryOnly) {
        await disable();
        if (current()) show(false, 'Đã tắt thông báo đẩy trên trình duyệt này.');
        return;
      }
      if (Notification.permission !== 'granted' && (await Notification.requestPermission()) !== 'granted') {
        show(false, 'Hãy cấp quyền thông báo trong cài đặt trình duyệt.');
        return;
      }
      const reg = await navigator.serviceWorker.ready;
      let sub = await reg.pushManager.getSubscription();
      if (!current()) return;
      if (tryOnly) {
        if (!sub) return show(false, 'Đăng ký đã hết. Bật lại để tiếp tục.');
        await post('/api/guard/push/test', { endpoint: sub.endpoint });
        if (current()) show(true, 'Đã xếp hàng gửi thử. Hãy kiểm tra thông báo trên máy này.');
        return;
      }
      const { publicKey } = await api('/api/guard/push/key');
      if (!current()) return;
      if (!publicKey)
        return show(false, 'Máy chủ chưa cấu hình Web Push. Bạn vẫn có thể bật báo khi mở trang.');
      // A stale or different household subscription must not receive future alerts.
      if (sub) await sub.unsubscribe();
      if (!current()) return;
      sub = await reg.pushManager.subscribe({
        userVisibleOnly: true,
        applicationServerKey: decode(publicKey),
      });
      try {
        if (!current()) return await sub.unsubscribe();
        await post('/api/guard/push/add', sub.toJSON());
        if (!current()) return await sub.unsubscribe();
      } catch (error) {
        await sub.unsubscribe();
        throw error;
      }
      show(true, 'Đã đăng ký. Gửi thử và kiểm tra cả khi màn hình khóa.');
    } catch (error) {
      if (current())
        show(tryOnly && active, error.message || 'Không thể cập nhật thông báo. Hãy kiểm tra quyền và mạng.');
    } finally {
      busy = false;
      enable.disabled = test.disabled = false;
    }
  }
  enable.onclick = () => change(false);
  test.onclick = () => change(true);
  window.homePush = {
    load,
    logout: async () => {
      generation++;
      identity = null;
      try {
        await disable();
      } catch {
        /* Browser notification permissions can also be revoked in Settings. */
      }
    },
  };
  load();
})();
