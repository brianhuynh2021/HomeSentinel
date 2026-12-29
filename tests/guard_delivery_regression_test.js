// Synthetic responses and fake camera frames only. No webcam, mailbox, or account is used.
// Each scenario loads the current browser guard in a fresh vm. Old assertions live in guard_camera_test.js.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const detection = fs.readFileSync('wwwroot/detection.js', 'utf8');
const personJs = fs.readFileSync('wwwroot/person.js', 'utf8');
const guardJs = fs.readFileSync('wwwroot/guard.js', 'utf8');
const tick = () => new Promise(resolve => setImmediate(resolve));

function http(status, body, retryAfter = null) {
  return {
    ok: status >= 200 && status < 300,
    status,
    headers: { get: () => retryAfter },
    json: async () => body
  };
}

function boot(options = {}) {
  let now = options.now ?? 1_700_000_000_000;
  let person = false;
  let frame = 0;
  let fetchImpl = options.fetch || null;
  const timers = [];
  const fetches = [];
  const streams = [];
  const elements = new Map();
  let issued = 0;
  const RealDate = Date;

  function el(id) {
    if (!elements.has(id)) {
      elements.set(id, {
        hidden: false, disabled: false, value: '', textContent: '', className: '', open: false, dataset: {}, listeners: {},
        addEventListener(type, fn) {
          if (!Array.isArray(this.listeners[type])) this.listeners[type] = [];
          this.listeners[type].push(fn);
        },
        removeEventListener(type, fn) {
          const list = this.listeners[type];
          if (!Array.isArray(list)) { delete this.listeners[type]; return; }
          this.listeners[type] = fn ? list.filter(item => item !== fn) : [];
        },
        querySelector() { return { disabled: false }; }
      });
    }
    return elements.get(id);
  }

  function makeStream(label) {
    const track = {
      label, readyState: 'live', stopped: false, listeners: {},
      addEventListener(type, fn) { this.listeners[type] = fn; },
      stop() { this.readyState = 'ended'; this.stopped = true; }
    };
    const stream = { label, track, getTracks: () => [track], getVideoTracks: () => [track] };
    streams.push(stream);
    return stream;
  }

  const video = el('#guard-video');
  video.readyState = 2;
  video.videoWidth = 640;
  video.videoHeight = 480;
  video.play = async () => {};
  el('#guard-zone').value = 'gate';
  el('#view-home').hidden = false;

  function armTimer(fn, ms) {
    const id = timers.length + 1;
    timers.push({ id, fn, ms: Number(ms) || 0, armed: true });
    return id;
  }
  function dropTimer(id) {
    const timer = timers.find(item => item.id === id);
    if (timer) timer.armed = false;
  }

  class FakeDate extends RealDate {
    constructor(...args) { super(...(args.length ? args : [now])); }
    static now() { return now; }
    static parse(value) { return RealDate.parse(value); }
    static UTC(...args) { return RealDate.UTC(...args); }
  }
  const math = Object.create(Math);
  math.random = () => 0;

  class SandboxAbortController {
    constructor() { this.signal = { aborted: false, listeners: [] }; }
    abort() {
      if (this.signal.aborted) return;
      this.signal.aborted = true;
      for (const fn of this.signal.listeners.splice(0)) fn();
    }
  }

  const context = vm.createContext({
    $: el,
    document: {
      hidden: false,
      createElement() {
        return {
          width: 0, height: 0,
          getContext() {
            return {
              drawImage() {},
              getImageData() {
                const data = new Uint8ClampedArray(64 * 48 * 4);
                data.fill(frame ? 100 : 0);
                return { data };
              }
            };
          },
          toBlob(cb) { cb(new Blob(['synthetic-jpeg'], { type: 'image/jpeg' })); }
        };
      },
      querySelectorAll: () => [],
      addEventListener() {}
    },
    window: {
      AudioContext: class {
        currentTime = 0; destination = {};
        async resume() {}
        createOscillator() { return { frequency: { setValueAtTime() {} }, connect: target => target, start() {}, stop() {} }; }
        createGain() { return { gain: { setValueAtTime() {}, exponentialRampToValueAtTime() {} }, connect: () => ({}) }; }
      },
      addEventListener() {},
      cocoSsd: { load: async () => ({ detect: async () => person ? [{ class: 'person', score: .9, bbox: [0, 0, 80, 160] }] : [] }) }
    },
    navigator: { mediaDevices: { getUserMedia: async () => device() } },
    IntersectionObserver: class { constructor() {} observe() {} },
    currentRole: 'owner',
    api: async path => {
      if (path === '/api/guard/settings') return { recipientEmails: ['test@example.com'], mailReady: true };
      if (String(path).startsWith('/api/guard/watch-start/')) {
        issued += 1;
        return { token: 'camera-' + issued, expiresAt: new RealDate(now + 43_200_000).toISOString() };
      }
      return {};
    },
    post: async () => {},
    trackJourney() {}, refreshHome() {}, loadIncidents() {}, disablePhoneSchedule() {}, stopPhoneCamera() {},
    setTimeout: armTimer, clearTimeout: dropTimer, setInterval: () => 1, clearInterval() {},
    Date: FakeDate, Math: math, Blob,
    crypto: { randomUUID: () => '00000000-0000-4000-8000-' + String(fetches.length + 1).padStart(12, '0') },
    performance: { now: () => now },
    fetch: (path, request) => {
      if (String(path).includes('/api/guard/watch-stop'))
        return Promise.resolve({ ok: true, status: 200, headers: { get: () => null }, json: async () => ({}) });
      const reason = String(path).match(/reason=([^&]+)/)?.[1] || '';
      fetches.push({ path: String(path), eventId: request?.headers?.['X-Guard-Event-ID'] || '', reason });
      if (options.timeout) {
        return new Promise((resolve, reject) => {
          const fail = () => reject(Object.assign(new Error('timeout'), { name: 'AbortError' }));
          const signal = request?.signal;
          if (!signal || signal.aborted) { fail(); return; }
          signal.listeners.push(fail);
        });
      }
      if (fetchImpl) return Promise.resolve(fetchImpl(path, request, fetches));
      return Promise.resolve(http(200, { sent: true, status: 'sent', hasPhoto: true }));
    }
  });
  if (options.timeout) context.AbortController = SandboxAbortController;

  let device = options.device || (async () => makeStream('live'));
  vm.runInContext(detection, context);
  vm.runInContext(personJs, context);
  vm.runInContext(guardJs, context);

  return {
    context, el, video, timers, fetches, streams, makeStream,
    get now() { return now; }, set now(value) { now = value; },
    set person(value) { person = value; }, set frame(value) { frame = value; },
    set device(value) { device = value; }, set fetchImpl(value) { fetchImpl = value; },
    set play(value) { video.play = value; },
    run(code) { return vm.runInContext(code, context); },
    async settle(limit = 30) {
      for (let i = 0; i < limit; i++) {
        await tick();
        const batch = timers.filter(item => item.armed && item.ms < 60000);
        if (!batch.length) {
          await tick();
          if (!timers.some(item => item.armed && item.ms < 60000)) return;
          continue;
        }
        for (const item of batch) item.armed = false;
        for (const item of batch) await item.fn();
      }
      throw new Error('timers did not settle');
    }
  };
}

async function ready(env) {
  for (let i = 0; i < 6 && !env.run('guardMailReady'); i++) await tick();
  assert.equal(env.run('guardMailReady'), true);
}
async function arm(env) {
  await ready(env);
  await env.el('#guard-arm').onclick();
  await tick();
  assert.equal(env.run('guardArmed'), true, env.el('#guard-status').textContent);
}
function lease(env) {
  env.run("guardLease={camera:'gate',token:'camera-1',until:Date.now()+3600000};guardArmed=true;guardGeneration=1;");
}
function personMails(env) { return env.fetches.filter(item => item.reason === 'person'); }
function lostMails(env) { return env.fetches.filter(item => item.reason === 'camera_lost'); }
function retryDelays(env) { return env.timers.filter(item => item.ms !== 20000 && item.ms < 60000).map(item => item.ms); }
function cooldownTimers(env) { return env.timers.filter(item => item.armed && item.ms >= 60000); }
function frameListeners(env) {
  const list = env.video.listeners.loadeddata;
  return Array.isArray(list) ? list : [];
}
async function flushCooldown(env) {
  await tick();
  const batch = cooldownTimers(env);
  assert.equal(batch.length, 1, 'a transient failure needs one 60 second recovery wait');
  assert.equal(batch[0].ms, 60000);
  for (const item of batch) item.armed = false;
  for (const item of batch) await item.fn();
  await env.settle();
}
async function flushOne(env) {
  await tick();
  const batch = env.timers.filter(item => item.armed);
  assert.ok(batch.length > 0, 'expected a scheduled timer');
  for (const item of batch) item.armed = false;
  for (const item of batch) await item.fn();
  await tick();
}
function finish(pending) { return pending.catch(() => {}); }

const results = [];
async function scenario(id, title, fn) {
  try {
    await fn();
    results.push({ id, title, ok: true });
    console.log('PASS ' + id + ' ' + title);
  } catch (error) {
    results.push({ id, title, ok: false, error: error.stack || String(error) });
    console.error('FAIL ' + id + ' ' + title + '\n' + (error.stack || error));
  }
}

(async () => {
  await scenario('1', 'HTTP 202 then HTTP 200 sent=true', async () => {
    const env = boot();
    let calls = 0;
    env.fetchImpl = () => {
      calls += 1;
      return calls === 1 ? http(202, { sent: false, status: 'sending' }, '2') : http(200, { sent: true, status: 'sent', hasPhoto: true });
    };
    lease(env);
    const pending = finish(env.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await tick();
    assert.equal(personMails(env).length, 1, 'the 202 response must stay in flight');
    assert.equal(env.run('guardMailState'), 'pending');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.notEqual(env.el('#guard-status').className, 'phone-status success');
    const waiting = env.timers.filter(item => item.armed);
    assert.equal(waiting.length, 1);
    assert.equal(waiting[0].ms, 2000, 'Retry-After must be honored');
    await env.settle();
    await pending;
    assert.equal(personMails(env).length, 2);
    assert.equal(personMails(env)[0].eventId, personMails(env)[1].eventId);
    assert.match(personMails(env)[0].eventId, /^[0-9a-f-]{36}$/i);
    assert.equal(env.run('guardMailState'), 'sent');
    assert.equal(env.run('guardPersonAlerted'), true);
    assert.equal(env.el('#guard-status').className, 'phone-status success');
  });

  await scenario('2', 'HTTP 202 until retries are exhausted', async () => {
    const env = boot();
    env.fetchImpl = () => http(202, { sent: false, status: 'sending' }, '1');
    lease(env);
    const pending = finish(env.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await env.settle();
    await pending;
    const mails = personMails(env);
    assert.equal(mails.length, 4, 'four attempts, then stop');
    assert.equal(new Set(mails.map(item => item.eventId)).size, 1);
    assert.equal(env.run('guardMailState'), 'failed');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.equal(env.el('#guard-status').className, 'phone-status');
    assert.match(env.el('#guard-status').textContent, /thất bại/);
    await tick();
    assert.equal(personMails(env).length, 4, 'no extra send after the retry limit');
  });

  await scenario('3', 'HTTP 200 with sent=false', async () => {
    const env = boot();
    env.fetchImpl = () => http(200, { sent: false, hasPhoto: true });
    lease(env);
    const pending = finish(env.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await env.settle();
    await pending;
    assert.equal(personMails(env).length, 1);
    assert.equal(env.run('guardMailState'), 'failed');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.equal(env.el('#guard-status').className, 'phone-status');
    assert.equal(env.timers.filter(item => item.armed).length, 0);
  });

  await scenario('4', 'HTTP 502 without Retry-After', async () => {
    const env = boot();
    assert.equal(env.run('guardRetryDelay(0,null)'), 1000);
    assert.equal(env.run('guardRetryDelay(0,undefined)'), 1000);
    assert.equal(env.run("guardRetryDelay(0,{headers:{get:()=>null}})"), 1000);
    assert.equal(env.run("guardRetryDelay(0,{headers:{get:()=>''}})"), 1000);
    assert.equal(env.run("guardRetryDelay(0,{headers:{get:()=>'   '}})"), 1000);
    assert.equal(env.run("guardRetryDelay(1,{headers:{get:()=>null}})"), 2000);
    assert.equal(env.run("guardRetryDelay(2,{headers:{get:()=>null}})"), 4000);
    assert.equal(env.run("guardRetryDelay(0,{headers:{get:()=>'0'}})"), 0, 'an explicit zero second delay is the server instruction');
    let calls = 0;
    env.fetchImpl = () => {
      calls += 1;
      return calls < 4 ? http(502, { message: 'SMTP down' }, null) : http(200, { sent: true, status: 'sent', hasPhoto: true });
    };
    lease(env);
    const pending = finish(env.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await env.settle();
    await pending;
    assert.deepEqual(retryDelays(env), [1000, 2000, 4000]);
    const mails = personMails(env);
    assert.equal(mails.length, 4);
    assert.equal(new Set(mails.map(item => item.eventId)).size, 1);
    assert.equal(env.run('guardMailState'), 'sent');
    assert.equal(env.run('guardPersonAlerted'), true);
  });

  await scenario('5', 'HTTP 429 with Retry-After', async () => {
    const env = boot();
    let calls = 0;
    env.fetchImpl = () => {
      calls += 1;
      return calls === 1 ? http(429, { message: 'slow down' }, '5') : http(200, { sent: true, status: 'sent', hasPhoto: true });
    };
    lease(env);
    const pending = finish(env.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await tick();
    assert.equal(env.timers.find(item => item.armed)?.ms, 5000);
    await env.settle();
    await pending;
    const mails = personMails(env);
    assert.equal(mails.length, 2);
    assert.equal(mails[0].eventId, mails[1].eventId);
    assert.equal(env.run('guardMailState'), 'sent');
    const future = new Date(env.now + 10000).toUTCString();
    const waited = env.run('guardRetryDelay(0,{headers:{get:()=>' + JSON.stringify(future) + '}})');
    assert.equal(waited, 10000, 'HTTP-date Retry-After should wait until that instant, got ' + waited);
    const past = new Date(env.now - 10000).toUTCString();
    assert.equal(env.run('guardRetryDelay(0,{headers:{get:()=>' + JSON.stringify(past) + '}})'), 1000);
  });

  await scenario('6', 'Network timeout', async () => {
    const env = boot({ timeout: true });
    lease(env);
    const pending = finish(env.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await env.settle();
    await pending;
    const mails = personMails(env);
    assert.equal(mails.length, 4);
    assert.equal(new Set(mails.map(item => item.eventId)).size, 1);
    assert.deepEqual(retryDelays(env), [1000, 2000, 4000]);
    assert.equal(env.run('guardMailState'), 'failed');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.equal(env.el('#guard-status').className, 'phone-status');
    assert.equal(cooldownTimers(env).length, 1);
    assert.equal(env.timers.filter(item => item.armed && item.ms < 60000).length, 0);
  });

  await scenario('7', 'SMTP unknown is not sent again', async () => {
    const env = boot();
    let unknown = true;
    env.fetchImpl = () => {
      if (unknown) { unknown = false; return http(200, { sent: false, status: 'unknown', message: 'Không xác nhận được email đã gửi. Không gửi lại để tránh thư trùng.' }); }
      return http(200, { sent: true, status: 'sent', hasPhoto: true });
    };
    await arm(env);
    env.person = true;
    await env.run('guardSample()');
    await env.settle();
    assert.equal(personMails(env).length, 1);
    assert.equal(env.run('guardMailState'), 'unknown');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.equal(env.el('#guard-status').className, 'phone-status');
    const first = personMails(env)[0].eventId;
    env.now += 1000;
    await env.run('guardSample()');
    await env.settle();
    assert.equal(personMails(env).length, 1, 'a person who remains must not open another send');
    env.person = false;
    env.now += 6000;
    await env.run('guardSample()');
    await tick();
    assert.equal(env.run('guardMailState'), 'idle');
    assert.equal(env.run('guardPersonAlerted'), false);
    env.person = true;
    env.now += 1000;
    await env.run('guardSample()');
    await env.settle();
    assert.equal(personMails(env).length, 2);
    assert.notEqual(personMails(env)[1].eventId, first);
    assert.equal(env.run('guardMailState'), 'sent');
  });

  await scenario('8', 'video.play() rejects', async () => {
    const env = boot();
    await arm(env);
    env.play = async () => { throw new Error('play failed'); };
    env.device = async () => env.makeStream('replug');
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await flushOne(env);
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
    assert.notEqual(env.run('guardRecoveryAttempts'), 0);
    assert.equal(env.run('guardStream'), null);
    assert.ok(env.streams.filter(item => item.label === 'replug').every(item => item.track.stopped));
    await env.settle();
    assert.equal(env.streams.filter(item => item.label === 'replug').length, 3, 'recovery stops at the existing limit');
    assert.equal(lostMails(env).length, 1);
    assert.equal(env.run('guardArmed'), false);
    assert.notEqual(env.run('guardSoundTimer'), null);
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
  });

  await scenario('9', 'Live stream with no frame', async () => {
    const env = boot();
    await arm(env);
    env.device = async () => {
      env.video.readyState = 0;
      env.video.videoWidth = 0;
      env.video.videoHeight = 0;
      return env.makeStream('blank');
    };
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await flushOne(env);
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
    assert.notEqual(env.run('guardRecoveryAttempts'), 0);
    assert.ok(env.timers.some(item => item.armed && item.ms === 1500), 'frame wait needs a timeout');
    await env.settle();
    assert.equal(env.streams.filter(item => item.label === 'blank').length, 3);
    assert.ok(env.streams.filter(item => item.label === 'blank').every(item => item.track.stopped));
    assert.equal(lostMails(env).length, 1);
    assert.equal(env.run('guardArmed'), false);
    assert.notEqual(env.run('guardSoundTimer'), null);
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
  });

  await scenario('10', 'Webcam unplugged then plugged back', async () => {
    const env = boot();
    await arm(env);
    let opened = 0;
    env.device = async () => {
      opened += 1;
      if (opened === 1) throw Object.assign(new Error('unplugged'), { name: 'NotFoundError' });
      env.video.readyState = 2;
      env.video.videoWidth = 640;
      env.video.videoHeight = 480;
      return env.makeStream('replugged');
    };
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await env.settle();
    assert.equal(opened, 2);
    assert.equal(lostMails(env).length, 0);
    assert.equal(env.run('guardSoundTimer'), null);
    assert.equal(env.run('guardArmed'), true);
    assert.equal(env.run('guardRecoveryAttempts'), 0);
    assert.equal(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
    assert.equal(env.el('#guard-status').className, 'phone-status success');
    assert.equal(env.run('guardStream').label, 'replugged');
    assert.equal(env.run('guardStream').track.stopped, false);
  });

  await scenario('11', 'Person stays during SMTP failure', async () => {
    const env = boot();
    let calls = 0;
    env.fetchImpl = () => {
      calls += 1;
      return calls <= 4 ? http(502, { message: 'SMTP down' }, null) : http(200, { sent: true, status: 'sent', hasPhoto: true });
    };
    await arm(env);
    env.person = true;
    env.frame = 1;
    await env.run('guardSample()');
    await env.settle();
    let mails = personMails(env);
    assert.equal(mails.length, 4);
    assert.equal(new Set(mails.map(item => item.eventId)).size, 1);
    assert.deepEqual(retryDelays(env), [1000, 2000, 4000]);
    assert.equal(env.run('guardMailState'), 'failed');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.equal(env.el('#guard-status').className, 'phone-status');
    const held = env.fetches.length;
    for (let i = 0; i < 3; i++) {
      env.now += 1000;
      await env.run('guardSample()');
      await tick();
    }
    assert.equal(env.fetches.length, held, 'frames while the person remains must not send more mail');
    env.person = false;
    env.now += 6000;
    await env.run('guardSample()');
    await tick();
    assert.equal(env.run('guardMailState'), 'idle');
    assert.equal(env.run('guardPersonAlerted'), false);
    env.person = true;
    env.now += 1000;
    await env.run('guardSample()');
    await env.settle();
    mails = personMails(env);
    assert.equal(mails.length, 5);
    assert.notEqual(mails[4].eventId, mails[0].eventId);
    assert.equal(env.run('guardMailState'), 'sent');
    assert.equal(env.run('guardPersonAlerted'), true);
  });

  await scenario('12', 'Disarm during retry', async () => {
    const env = boot();
    env.fetchImpl = () => http(502, { message: 'SMTP down' }, '5');
    await arm(env);
    env.person = true;
    await env.run('guardSample()');
    await tick();
    assert.equal(personMails(env).length, 1);
    assert.equal(env.timers.find(item => item.armed)?.ms, 5000);
    await env.el('#guard-disarm').onclick();
    await env.settle();
    assert.equal(personMails(env).length, 1);
    assert.equal(env.run('guardArmed'), false);
    assert.notEqual(env.run('guardMailState'), 'sent');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.notEqual(env.el('#guard-status').textContent, 'Đã gửi email kèm ảnh.');
  });

  await scenario('13', 'Logout during recovery', async () => {
    const env = boot();
    await arm(env);
    let release;
    env.device = () => new Promise(resolve => { release = resolve; });
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await tick();
    const timer = env.timers.find(item => item.armed);
    assert.ok(timer);
    timer.armed = false;
    const pending = timer.fn();
    await tick();
    assert.equal(typeof release, 'function');
    await env.el('#guard-disarm').onclick();
    await tick();
    const late = env.makeStream('late');
    release(late);
    await pending;
    await env.settle();
    assert.equal(late.track.stopped, true);
    assert.equal(env.run('guardArmed'), false);
    assert.equal(lostMails(env).length, 0);
    assert.equal(env.run('guardSoundTimer'), null);
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
  });

  await scenario('14', 'Old session callback does not affect the new session', async () => {
    const env = boot();
    let releaseFetch;
    env.fetchImpl = () => new Promise(resolve => { releaseFetch = resolve; });
    await arm(env);
    env.person = true;
    await env.run('guardSample()');
    await tick();
    assert.equal(personMails(env).length, 1);
    env.person = false;
    let releasePlay;
    env.play = () => new Promise(resolve => { releasePlay = resolve; });
    env.device = async () => env.makeStream('stale');
    await env.el('#guard-disarm').onclick();
    await tick();
    env.play = async () => {};
    env.device = async () => env.makeStream('fresh');
    await env.el('#guard-arm').onclick();
    await tick();
    const fresh = env.run('guardStream');
    assert.equal(fresh.label, 'fresh');
    env.el('#guard-status').textContent = 'PHIÊN MỚI';
    env.el('#guard-status').className = 'phone-status success';
    releaseFetch(http(200, { sent: true, status: 'sent', hasPhoto: true }));
    await tick();
    await env.settle();
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.notEqual(env.run('guardMailState'), 'sent');
    assert.equal(personMails(env).length, 1);
    assert.equal(env.run('guardStream'), fresh);
    assert.equal(fresh.track.stopped, false);
    assert.equal(env.el('#guard-status').textContent, 'PHIÊN MỚI');
    env.video.readyState = 0;
    env.video.videoWidth = 0;
    env.video.videoHeight = 0;
    env.device = async () => {
      env.video.readyState = 0;
      env.video.videoWidth = 0;
      env.video.videoHeight = 0;
      return env.makeStream('stale-frame');
    };
    fresh.track.readyState = 'ended';
    fresh.track.listeners.ended();
    await flushOne(env);
    const stale = env.run('guardStream');
    assert.equal(stale.label, 'stale-frame');
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
    env.video.readyState = 2;
    env.video.videoWidth = 640;
    env.video.videoHeight = 480;
    env.play = async () => {};
    env.device = async () => env.makeStream('fresh-2');
    await env.el('#guard-disarm').onclick();
    await env.el('#guard-arm').onclick();
    await tick();
    const fresh2 = env.run('guardStream');
    const status = env.el('#guard-status').textContent;
    for (const fn of frameListeners(env).slice()) fn();
    await env.settle();
    assert.equal(env.run('guardStream'), fresh2);
    assert.equal(fresh2.track.stopped, false);
    assert.equal(stale.track.stopped, true);
    assert.equal(env.el('#guard-status').textContent, status);
    assert.equal(env.run('guardArmed'), true);
    assert.equal(lostMails(env).length, 0);
    assert.equal(env.run('guardPersonAlerted'), false);
  });

  await scenario('15', 'HTTP 200 without an explicit sent confirmation', async () => {
    const env = boot();
    env.fetchImpl = () => http(200, {});
    lease(env);
    const pending = finish(env.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await env.settle();
    await pending;
    assert.equal(personMails(env).length, 1);
    assert.equal(env.run('guardMailState'), 'unknown');
    assert.equal(env.run('guardPersonAlerted'), false);
    assert.equal(env.el('#guard-status').className, 'phone-status');
    assert.equal(cooldownTimers(env).length, 0);
    const broken = boot();
    broken.fetchImpl = () => ({ ok: true, status: 200, headers: { get: () => null }, json: async () => { throw new Error('invalid json'); } });
    lease(broken);
    const second = finish(broken.run("triggerGuard('person', new Blob(['x'],{type:'image/jpeg'}))"));
    await broken.settle();
    await second;
    assert.equal(personMails(broken).length, 1);
    assert.equal(broken.run('guardMailState'), 'unknown');
    assert.equal(broken.run('guardPersonAlerted'), false);
    assert.equal(broken.el('#guard-status').className, 'phone-status');
  });

  await scenario('16', 'SMTP recovers after 60 seconds while the person remains', async () => {
    const env = boot();
    let down = true;
    env.fetchImpl = () => down ? http(502, { message: 'SMTP down' }, null) : http(200, { sent: true, status: 'sent', hasPhoto: true });
    await arm(env);
    env.person = true;
    env.frame = 1;
    await env.run('guardSample()');
    await env.settle();
    assert.equal(personMails(env).length, 4);
    assert.equal(new Set(personMails(env).map(item => item.eventId)).size, 1);
    assert.equal(env.run('guardMailState'), 'failed');
    assert.equal(env.run('guardPersonAlerted'), false);
    const held = env.fetches.length;
    env.now += 59000;
    await env.run('guardSample()');
    await tick();
    assert.equal(env.fetches.length, held, 'frames before the cooldown must not send more mail');
    down = false;
    await flushCooldown(env);
    const mails = personMails(env);
    assert.equal(mails.length, 5);
    assert.notEqual(mails[4].eventId, mails[0].eventId);
    assert.equal(env.run('guardMailState'), 'sent');
    assert.equal(env.run('guardPersonAlerted'), true);
    assert.equal(env.el('#guard-status').className, 'phone-status success');
    assert.equal(cooldownTimers(env).length, 0);
  });

  await scenario('17', 'Recovery stays bounded and skips unknown, permanent, and disarm', async () => {
    const exhausted = boot();
    exhausted.fetchImpl = () => http(502, { message: 'SMTP down' }, null);
    await arm(exhausted);
    exhausted.person = true;
    exhausted.frame = 1;
    await exhausted.run('guardSample()');
    await exhausted.settle();
    assert.equal(personMails(exhausted).length, 4);
    for (let round = 0; round < 3; round++) {
      const before = personMails(exhausted).length;
      await flushCooldown(exhausted);
      const added = personMails(exhausted).slice(before);
      assert.equal(added.length, 4);
      assert.equal(new Set(added.map(item => item.eventId)).size, 1);
    }
    assert.equal(personMails(exhausted).length, 16);
    assert.equal(cooldownTimers(exhausted).length, 0, 'recovery stops after three extra rounds');
    exhausted.now += 60000;
    await exhausted.run('guardSample()');
    await exhausted.settle();
    assert.equal(personMails(exhausted).length, 16);

    const unknown = boot();
    unknown.fetchImpl = () => http(200, { sent: false, status: 'unknown' });
    await arm(unknown);
    unknown.person = true;
    await unknown.run('guardSample()');
    await unknown.settle();
    unknown.now += 120000;
    await unknown.run('guardSample()');
    await unknown.settle();
    assert.equal(personMails(unknown).length, 1);
    assert.equal(cooldownTimers(unknown).length, 0);

    const permanent = boot();
    permanent.fetchImpl = () => http(422, { message: 'rejected' });
    await arm(permanent);
    permanent.person = true;
    await permanent.run('guardSample()');
    await permanent.settle();
    permanent.now += 120000;
    await permanent.run('guardSample()');
    await permanent.settle();
    assert.equal(personMails(permanent).length, 1);
    assert.equal(cooldownTimers(permanent).length, 0);

    const stopped = boot();
    stopped.fetchImpl = () => http(502, { message: 'SMTP down' }, null);
    await arm(stopped);
    stopped.person = true;
    await stopped.run('guardSample()');
    await stopped.settle();
    assert.equal(cooldownTimers(stopped).length, 1);
    await stopped.el('#guard-disarm').onclick();
    await stopped.settle();
    assert.equal(personMails(stopped).length, 4);
    assert.equal(cooldownTimers(stopped).length, 0);
    assert.equal(stopped.run('guardArmed'), false);
  });

  await scenario('18', 'Recovery removes the frame listener', async () => {
    const env = boot();
    await arm(env);
    let callbacks = 0;
    env.video.requestVideoFrameCallback = () => ++callbacks;
    env.video.cancelVideoFrameCallback = () => { callbacks = Math.max(0, callbacks - 1); };
    env.device = async () => {
      env.video.readyState = 0;
      env.video.videoWidth = 0;
      env.video.videoHeight = 0;
      return env.makeStream('blank');
    };
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await flushOne(env);
    assert.equal(frameListeners(env).length, 1);
    const waiting = env.timers.filter(item => item.armed && item.ms === 1500);
    assert.equal(waiting.length, 1);
    waiting[0].armed = false;
    await waiting[0].fn();
    await tick();
    assert.equal(frameListeners(env).length, 0);
    assert.equal(callbacks, 0);
    await flushOne(env);
    assert.equal(frameListeners(env).length, 1);
    await env.el('#guard-disarm').onclick();
    await tick();
    assert.equal(frameListeners(env).length, 0);
    assert.equal(callbacks, 0);
    assert.equal(lostMails(env).length, 0);
  });

  await scenario('19', 'A hung video.play() times out', async () => {
    const env = boot();
    await arm(env);
    let releasePlay;
    env.play = () => new Promise(resolve => { releasePlay = resolve; });
    env.device = async () => env.makeStream('hung');
    env.video.readyState = 2;
    env.video.videoWidth = 640;
    env.video.videoHeight = 480;
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    const outcome = await Promise.race([
      flushOne(env).then(() => 'done'),
      new Promise(resolve => setTimeout(() => resolve('hung'), 500))
    ]);
    assert.equal(outcome, 'done', 'play() must not block the recovery timeout');
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
    const waiting = env.timers.filter(item => item.armed && item.ms === 1500);
    assert.equal(waiting.length, 1);
    waiting[0].armed = false;
    await waiting[0].fn();
    await tick();
    assert.equal(env.run('guardStream'), null);
    assert.ok(env.streams.some(item => item.label === 'hung' && item.track.stopped));
    assert.equal(frameListeners(env).length, 0);
    env.play = async () => {};
    env.device = async () => env.makeStream('fresh');
    await env.el('#guard-disarm').onclick();
    await env.el('#guard-arm').onclick();
    await tick();
    const fresh = env.run('guardStream');
    const status = env.el('#guard-status').textContent;
    releasePlay();
    await tick();
    await env.settle();
    assert.equal(env.run('guardStream'), fresh);
    assert.equal(fresh.track.stopped, false);
    assert.equal(env.el('#guard-status').textContent, status);
    assert.equal(env.run('guardArmed'), true);
    assert.notEqual(status, 'Đã kết nối lại camera.');
  });

  await scenario('20', 'guardSample must not cancel an active playback recovery timeout', async () => {
    const env = boot();
    await arm(env);
    env.play = () => new Promise(() => {});
    env.device = async () => {
      env.video.readyState = 2;
      env.video.videoWidth = 640;
      env.video.videoHeight = 480;
      return env.makeStream('hung-sample');
    };
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await flushOne(env);
    const attempts = env.run('guardRecoveryAttempts');
    assert.notEqual(attempts, 0);
    assert.notEqual(env.run('guardFrameTimer'), null);
    assert.equal(env.timers.filter(item => item.armed && item.ms === 1500).length, 1);
    await env.run('guardSample()');
    await tick();
    assert.notEqual(env.run('guardFrameTimer'), null, 'sampling cleared the playback timeout');
    assert.equal(env.timers.filter(item => item.armed && item.ms === 1500).length, 1);
    assert.equal(env.run('guardRecoveryAttempts'), attempts);
    assert.equal(env.run('guardArmed'), true);
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
  });

  await scenario('21', 'loadeddata must not confirm recovery while video.play() is still pending', async () => {
    const env = boot();
    await arm(env);
    let releasePlay;
    env.play = () => new Promise(resolve => { releasePlay = resolve; });
    env.device = async () => {
      env.video.readyState = 2;
      env.video.videoWidth = 640;
      env.video.videoHeight = 480;
      return env.makeStream('hung-frame');
    };
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await flushOne(env);
    assert.equal(frameListeners(env).length, 1);
    assert.notEqual(env.run('guardRecoveryAttempts'), 0);
    for (const fn of frameListeners(env).slice()) fn();
    await tick();
    assert.notEqual(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
    assert.notEqual(env.el('#guard-status').className, 'phone-status success');
    assert.notEqual(env.run('guardRecoveryAttempts'), 0);
    assert.equal(env.timers.filter(item => item.armed && item.ms === 1500).length, 1);
    assert.equal(env.run('guardArmed'), true);
    releasePlay();
    await tick();
    assert.equal(env.el('#guard-status').textContent, 'Đã kết nối lại camera.');
    assert.equal(env.run('guardRecoveryAttempts'), 0);
    assert.equal(env.timers.filter(item => item.armed && item.ms === 1500).length, 0);
  });

  await scenario('22', 'HTTP 202 across cooldown must preserve the original event identity and prevent duplicate delivery', async () => {
    const env = boot();
    let accept = false;
    env.fetchImpl = () => accept
      ? http(200, { sent: true, status: 'sent', hasPhoto: true })
      : http(202, { sent: false, status: 'sending' }, '1');
    await arm(env);
    env.person = true;
    env.frame = 1;
    await env.run('guardSample()');
    await env.settle();
    const first = personMails(env);
    assert.equal(first.length, 4);
    assert.equal(new Set(first.map(item => item.eventId)).size, 1);
    const original = first[0].eventId;
    await flushCooldown(env);
    const across = personMails(env);
    assert.equal(across.length, 8);
    assert.equal(new Set(across.map(item => item.eventId)).size, 1, 'cooldown must not mint a second event id while HTTP 202 is still in progress');
    assert.equal(across[7].eventId, original);
    accept = true;
    await flushCooldown(env);
    const done = personMails(env);
    assert.equal(done.length, 9);
    assert.equal(new Set(done.map(item => item.eventId)).size, 1);
    assert.equal(done[8].eventId, original);
    assert.equal(env.run('guardMailState'), 'sent');
    assert.equal(env.run('guardPersonAlerted'), true);
    assert.equal(cooldownTimers(env).length, 0);
  });

  await scenario('23', 'Keep the pending event across a timeout and cooldown', async () => {
    const env = boot();
    let calls = 0;
    env.fetchImpl = () => {
      calls++;
      if (calls <= 3) return http(202, { sent: false, status: 'sending' }, '2');
      if (calls === 4) throw new DOMException('Timed out', 'AbortError');
      return http(200, { sent: true, status: 'sent', hasPhoto: true });
    };
    await arm(env);
    env.person = true;
    await env.run('guardSample()');
    await env.settle();
    assert.equal(personMails(env).length, 4);
    await flushCooldown(env);
    const mails = personMails(env);
    assert.equal(mails.length, 5);
    assert.equal(new Set(mails.map(item => item.eventId)).size, 1);
    assert.equal(env.run('guardMailState'), 'sent');
  });

  await scenario('24', 'Pause person detection and email until playback recovers', async () => {
    const env = boot();
    await arm(env);
    let resume;
    env.play = () => new Promise(resolve => { resume = resolve; });
    env.device = async () => env.makeStream('pending-play');
    env.streams[0].track.readyState = 'ended';
    env.streams[0].track.listeners.ended();
    await flushOne(env);
    assert.ok(env.run('guardFrameTimer'));
    let detections = 0;
    env.context.detectPeople = async () => {
      detections++;
      return [{ bbox: [0, 0, 80, 160] }];
    };
    await env.run('guardSample()');
    await tick();
    assert.deepEqual([detections, personMails(env).length], [0, 0]);
    resume();
    await tick();
    await env.run('guardSample()');
    await tick();
    assert.deepEqual([detections, personMails(env).length], [1, 1]);
  });

  await scenario('25', 'A second sample waits while detection is still running', async () => {
    const env = boot();
    await arm(env);
    let release;
    env.context.detectPeople = () => new Promise(resolve => { release = resolve; });
    const first = env.run('guardSample()');
    await tick();
    assert.equal(env.run('guardSampling'), true);
    await env.run('guardSample()');
    assert.equal(personMails(env).length, 0);
    release([]);
    await first;
    assert.equal(personMails(env).length, 0);
  });

  await scenario('26', 'A detector result that arrives after disarm does not send email', async () => {
    const env = boot();
    await arm(env);
    let release;
    env.context.detectPeople = () => new Promise(resolve => { release = () => resolve([{ bbox: [0, 0, 80, 160] }]); });
    const pending = env.run('guardSample()');
    await tick();
    env.run('disarmGuard()');
    release();
    await pending;
    assert.equal(personMails(env).length, 0);
    assert.equal(env.run('guardArmed'), false);
  });

  await scenario('27', 'Repeated detector failures stop the guard without sending email', async () => {
    const env = boot();
    await arm(env);
    env.context.detectPeople = async () => { throw new Error('detector unavailable'); };
    for (let i = 0; i < 3; i++) await env.run('guardSample()');
    assert.equal(env.run('guardArmed'), true);
    await env.run('guardSample()');
    await tick();
    assert.equal(env.run('guardArmed'), false);
    assert.equal(personMails(env).length, 0);
  });

  const failed = results.filter(item => !item.ok);
  console.log('REGRESSION ' + (results.length - failed.length) + '/' + results.length + ' passed');
  if (failed.length) process.exitCode = 1;
})().catch(error => { console.error(error); process.exitCode = 1; });
