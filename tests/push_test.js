const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const tick = () => new Promise((resolve) => setImmediate(resolve));
const code = fs.readFileSync('wwwroot/push.js', 'utf8');
function fixture(configured = true) {
  const elements = {},
    calls = [];
  let sub = null,
    token = 'session',
    prompts = 0;
  const $ = (name) => (elements[name] ??= {});
  const reg = {
    pushManager: {
      async getSubscription() {
        return sub;
      },
      async subscribe(options) {
        assert(options.userVisibleOnly);
        assert.equal(options.applicationServerKey.length, 65);
        return (sub = {
          endpoint: 'https://synthetic.invalid/subscription',
          async unsubscribe() {
            sub = null;
            return true;
          },
          toJSON() {
            return { endpoint: this.endpoint, keys: {} };
          },
        });
      },
    },
  };
  const context = {
    $,
    window: { isSecureContext: true, PushManager: {} },
    navigator: { serviceWorker: { ready: Promise.resolve(reg), getRegistration: async () => reg } },
    sessionStorage: { getItem: () => token },
    atob,
    Uint8Array,
    AbortSignal,
    Notification: {
      permission: 'default',
      async requestPermission() {
        prompts++;
        return 'granted';
      },
    },
    api: async () => ({ publicKey: configured ? Buffer.alloc(65).toString('base64url') : '' }),
    post: async (path, body) => {
      calls.push(path);
      return { active: !!sub };
    },
    fetch: async (path) => {
      calls.push(path);
      return { ok: true };
    },
  };
  context.window.Notification = context.Notification;
  vm.runInNewContext(code, context);
  return { $, calls, context, prompts: () => prompts, current: () => sub };
}
(async () => {
  const f = fixture();
  await tick();
  assert.equal(f.prompts(), 0);
  await f.$('#push-enable').onclick();
  assert.equal(f.prompts(), 1);
  assert(f.current());
  assert.equal(f.$('#push-test').hidden, false);
  await f.$('#push-test').onclick();
  await f.$('#push-enable').onclick();
  assert.equal(f.current(), null);
  assert.deepEqual(f.calls, ['/api/guard/push/add', '/api/guard/push/test', '/api/guard/push/remove']);
  await f.$('#push-enable').onclick();
  await f.context.window.homePush.logout();
  assert.equal(f.current(), null);
  const disabled = fixture(false);
  await tick();
  await disabled.$('#push-enable').onclick();
  assert.match(disabled.$('#push-info').textContent, /chưa cấu hình/);
  assert.equal(disabled.current(), null);
  assert.equal(disabled.prompts(), 0);
  console.log('PASS: push opt-in, test message, disable, logout and unconfigured server');
})().catch((err) => {
  console.error(err);
  process.exitCode = 1;
});
