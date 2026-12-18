// Exercise the quick-camera lifecycle with synthetic frames and a controlled clock.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const flush = () => new Promise((resolve) => setImmediate(resolve));

function phone(linked = false, cameras = ['rear'], overnight = false) {
  let activeId;
  const opened = [];
  const handlers = {},
    elements = {},
    calls = [];
  const element = (selector) =>
    (elements[selector] ??= {
      style: {},
      classList: { toggle() {} },
      addEventListener() {},
    });
  const pixels = new Uint8ClampedArray(80 * 60 * 4).fill(100);
  let now = 0,
    poll,
    frame,
    active = false,
    revoked = false,
    pulse = null,
    delay = null;
  const video = element('#video');
  Object.assign(video, {
    readyState: 4,
    videoWidth: 640,
    videoHeight: 480,
    play: async () => {},
    requestVideoFrameCallback(cb) {
      frame = cb;
      return 1;
    },
    cancelVideoFrameCallback() {
      frame = null;
    },
  });
  const track = {
    addEventListener() {},
    getSettings: () => ({deviceId:activeId,facingMode:activeId === 'rear'?'environment':'user'}),
    stop() {
      active = false;
    },
  };
  const addEventListener = (type, cb) => (handlers[type] = cb);
  const document = {
    body: { dataset: {} },
    querySelector: element,
    addEventListener,
    createElement: () => ({
      getContext: () => ({
        drawImage() {},
        getImageData: () => ({ data: pixels }),
      }),
    }),
  };
  const location = { hash: linked ? '#' + 'a'.repeat(64) : '', pathname: '/camera.html' };
  if (overnight) location.hash = '#protect.test';
  const ctx = vm.createContext({
    laptopAlbum: () => ({lock(){}, active:()=>false}),
    sessionStorage: {
      getItem(name) {
        return ({
          'hs-protect':JSON.stringify({time:Date.now(),nonce:'test',auto:true,local:true,overnight:true}),
          'homesentinel-auth':'expired',
          'homesentinel-user':JSON.stringify({role:'owner',expiresAt:'2020-01-01T00:00:00Z'})
        })[name];
      },
      removeItem() {}
    },
    document,
    getPersonDetector: async () => ({}),
    detectPeople: async () => [],
    location,
    window: { addEventListener },
    performance: { now: () => now },
    history: {
      replaceState() {
        location.hash = '';
      },
    },
    setInterval(cb) {
      poll = cb;
      return 1;
    },
    clearInterval() {
      poll = null;
    },
    AbortController,
    setTimeout,
    clearTimeout,
    navigator: {
      mediaDevices: {
        enumerateDevices: async () => cameras.map(deviceId=>({kind:'videoinput',deviceId})),
        async getUserMedia(options) {
          assert.equal(active,false,'must stop previous camera before opening another');
          activeId = options.video.deviceId?.exact || (options.video.facingMode?.exact==='user' ? 'front' : cameras[0]);
          opened.push(activeId);
          assert.equal(options.audio, false);
          if (delay) await delay;
          active = true;
          return { getTracks: () => [track], getVideoTracks: () => [track] };
        },
      },
    },
    async fetch(url, options) {
      calls.push({ url, options });
      return {
        status: revoked ? 401 : 200,
        ok: !revoked,
        json: async () => ({
          night: true,
          pulse,
          secret: 'b'.repeat(64),
          cameraId: 'front',
          expiresAt: 100000,
        }),
      };
    },
  });
  for (const file of ['placement', 'night', 'camera'])
    vm.runInContext(fs.readFileSync('wwwroot/' + file + '.js', 'utf8'), ctx);
  assert.equal(location.hash, '');
  assert.equal(calls.length, 0, 'loading the link must not claim it');
  return {
    calls,
    opened,
    flipVisible: ()=>!element('#flip').hidden,
    paint(value) {
      pixels.fill(value);
    },
    asset() {
      const frame = element('#frame');
      frame.getBoundingClientRect = () => ({ left: 0, top: 0, width: 100, height: 100 });
      frame.setPointerCapture = () => {};
      element('#edit-asset').onclick();
      const e = { isPrimary: true, pointerId: 1, clientX: 0, clientY: 0 };
      frame.onpointerdown(e);
      frame.onpointermove({ ...e, clientX: 40, clientY: 40 });
      frame.onpointerup(e);
    },
    power(mode) {
      element('#power').value = mode;
    },
    connectSensor() {
      const link = element('#night-link');
      link.checked = true;
      link.onchange();
    },
    trigger(id) {
      pulse = id;
    },
    holdOpen() {
      let release;
      delay = new Promise((resolve) => (release = resolve));
      return release;
    },
    active: () => active,
    phase: () => document.body.dataset.phase,
    click(id) {
      if (id==='open' || id==='protect') {
        element('#preview-first').checked=id==='open';
        return element('#protect').onclick();
      }
      return element('#'+id).onclick();
    },
    revoke() {
      revoked = true;
    },
    hide() {
      document.hidden = true;
      handlers.visibilitychange();
    },
    async advance(ms, fresh = true) {
      now += ms;
      video.currentTime = now / 1000;
      if (fresh) frame?.();
      poll();
      await flush();
    },
    move(level = 220) {
      pixels.fill(level, 0, pixels.length / 10);
    },
  };
}

(async () => {
  const guard = phone(false,['webcam'],true);
  await flush();
  assert.equal(guard.phase(),'countdown');
  await guard.advance(5000);
  for(let i=0;i<241;i++) await guard.advance(4000);
  assert.equal(guard.phase(),'armed');
  assert.deepEqual(guard.opened,['webcam']);
  assert.deepEqual(guard.calls,[]);
  guard.hide();
  assert.equal(guard.active(),false);
  console.log('PASS: laptop stays armed beyond 15 minutes without a valid login, stops when hidden');
  const laptop = phone(false,['webcam']);
  await laptop.click('protect');
  assert.equal(laptop.flipVisible(),false,'no switch with one camera');
  laptop.hide();
  const dual = phone(false,['rear','front']);
  await dual.click('protect');
  assert.equal(dual.flipVisible(),true,'switch during countdown');
  await dual.click('flip');
  assert.equal(dual.phase(),'countdown');
  assert.deepEqual(dual.opened,['rear','front']);
  await dual.advance(5000);
  assert.equal(dual.phase(),'armed');
  assert.equal(dual.flipVisible(),true);
  await dual.click('flip');
  assert.deepEqual(dual.opened,['rear','front','rear']);
  dual.hide();
  assert.equal(dual.active(),false);
  console.log('PASS: one physical camera at a time and rearm after flipping');
  const fast = phone();
  await fast.click('protect');
  assert.equal(fast.phase(), 'countdown');
  await fast.advance(5000);
  assert.equal(fast.phase(), 'armed');
  for (let i=0;i<4;i++) await fast.advance(4000);
  assert.equal(fast.phase(), 'waiting');
  assert.equal(fast.active(), false);
  await fast.click('check-now');
  assert.equal(fast.active(), true);
  fast.hide();
  assert.equal(fast.active(), false);
  assert.deepEqual(fast.calls, []);
  console.log('PASS: one-tap local protection checks before releasing camera and wakes for live view');

  const local = phone();
  await local.click('open');
  await local.click('arm');
  await local.advance(5000);
  assert.equal(local.phase(), 'armed');
  local.move();
  await local.advance(250);
  assert.equal(local.calls.length, 0);
  await local.advance(5100, false);
  assert.equal(local.active(), false, 'advancing clock without new frames must stop camera');
  await local.click('open');
  local.hide();
  assert.equal(local.active(), false);

  const eco = phone();
  await eco.click('open');
  eco.power('event');
  await eco.click('arm');
  assert.equal(eco.phase(), 'preview', 'event mode needs an enabled trigger');
  eco.power('balanced');
  await eco.click('arm');
  await eco.advance(5000);
  assert.equal(eco.phase(), 'waiting');
  assert.equal(eco.active(), false, 'preview track must stop');
  await eco.advance(59999);
  assert.equal(eco.active(), false);
  await eco.advance(1);
  assert.equal(eco.active(), true);
  await eco.advance(4000);
  await eco.advance(4000);
  await eco.advance(2000);
  assert.equal(eco.active(), false, 'periodic check releases the track again');
  const release = eco.holdOpen();
  const pending = eco.click('check-now');
  assert.equal(eco.phase(), 'waking');
  eco.hide();
  release();
  await pending;
  assert.equal(eco.active(), false, 'late permission must release a cancelled track');
  assert.equal(eco.phase(), 'off');

  const event = phone(true);
  await event.click('open');
  event.power('event');
  event.connectSensor();
  await event.click('arm');
  await event.advance(5000);
  assert.equal(event.active(), false);
  const health = event.calls.find((c) => c.url.endsWith('/signal'));
  assert.deepEqual(JSON.parse(health.options.body), { type: 'heartbeat', light: 'waiting' });
  await event.advance(90000);
  assert.equal(event.active(), false, 'no timed camera in event-only mode');
  event.trigger('a');
  await event.advance(2500);
  assert.equal(event.active(), true, 'linked sensor wakes the camera');
  for (let i = 0; i < 5; i++) await event.advance(3000);
  assert.equal(event.phase(), 'waiting');
  await event.advance(4000);
  assert.equal(event.active(), false, 'duplicate pulse cannot reopen camera');
  event.revoke();
  await event.advance(4000);
  assert.equal(event.phase(), 'off', 'revocation during standby disarms');
  console.log('PASS: balanced checks, linked wake, replay, standby revoke and cancellation');
  const zones = phone(true);
  await zones.click('open');
  zones.asset();
  await zones.click('arm');
  await zones.advance(5000);
  zones.move();
  await zones.advance(250);
  zones.move(100);
  await zones.advance(250);
  const types = () => zones.calls.map((c) => JSON.parse(c.options.body).type);
  assert(types().includes('asset_motion'), 'asset motion bypasses ordinary movement cooldown');
  zones.paint(0);
  for (let i = 0; i < 7; i++) await zones.advance(1000);
  assert.equal(types().filter((t) => t === 'camera_obstructed').length, 1);
  zones.hide();
  console.log('PASS: nested asset priority and one obstruction report');
  const paired = phone(true);
  await paired.click('open');
  await paired.advance(250);
  paired.move();
  await paired.advance(250);
  assert.equal(paired.calls.length, 1, 'preview must not send signals');
  await paired.click('arm');
  await paired.advance(4500);
  assert.equal(paired.calls.length, 1, 'no signals during countdown');
  await paired.advance(500);
  paired.move(100);
  await paired.advance(250);
  paired.move();
  await paired.advance(250);
  assert.equal(paired.calls.length, 3, 'motion during cooldown should be suppressed');
  // Reopening is allowed within this tab without another exchange.
  await paired.click('stop');
  await paired.click('open');
  await paired.click('arm');
  await paired.advance(5000);
  paired.revoke();
  await paired.advance(250);
  for (let i = 0; i < 12 && paired.active(); i++) await paired.advance(5000);
  assert.equal(paired.active(), false, 'stop on revoked grant');
  for (const [index, { url, options }] of paired.calls.entries()) {
    assert.equal(url, '/api/guard/quick-camera/' + (index ? 'signal' : 'claim'));
    assert.equal(options.credentials, 'omit');
    assert.equal(options.headers.Authorization, 'Camera ' + (index ? 'b' : 'a').repeat(64));
    assert.deepEqual(
      JSON.parse(options.body),
      index ? { light: 'normal', type: index === 2 ? 'motion_detected' : 'heartbeat' } : {},
    );
  }
  assert.equal(paired.calls.length, 5);
  console.log('PASS: quick trial, frame stalling, pairing, countdown, visibility and revoke');
})().catch((err) => {
  console.error(err);
  process.exitCode = 1;
});
