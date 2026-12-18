const assert = require('node:assert/strict');
const fs = require('node:fs'),
  vm = require('node:vm');
const context = vm.createContext({});
vm.runInContext(fs.readFileSync('wwwroot/night.js', 'utf8'), context);
const light = context.nightExposure();
assert.equal(light(10), false);
assert.equal(light(15), false);
assert.equal(light(100), true);
assert.equal(light(105), false);
assert.equal(light(98), false);
const noise = context.noiseMeter();
for (let i = 0; i < 20; i++) assert.equal(noise(0.015), false);
assert.equal(noise(0.018), false);
assert.equal(noise(0.3), true);
assert.equal(noise(0.35), false);
assert.equal(noise(0.25), false);
console.log('PASS: light transition and local sound onset, no continuous re-trigger');

async function verifyTorch() {
  let now = 0,
    callback,
    off = false,
    failed = false,
    activated = 0;
  const changes = [],
    calls = [],
    elements = new Map();
  function node(id) {
    if (!elements.has(id)) elements.set(id, { checked: false, hidden: false });
    return elements.get(id);
  }
  const track = {
    getCapabilities: () => ({ torch: true }),
    getSettings: () => ({ torch: changes.at(-1) }),
    applyConstraints: async ({ advanced }) => changes.push(advanced[0].torch),
  };
  Object.assign(context, {
    document: {
      hidden: false,
      querySelector: node,
      createElement: () => ({ getContext: () => ({ drawImage() {} }) }),
    },
    navigator: {},
    clearInterval,
    performance: { now: () => now },
    setTimeout(fn, ms) {
      assert.equal(ms, 5000);
      callback = fn;
      return 1;
    },
    clearTimeout() {
      callback = null;
    },
    getPersonDetector: async () => ({}),
    detectPeople: async () => {
      activated++;
      return [{}];
    },
  });
  const guard = context.createNightGuard(
    track,
    true,
    async () => {
      calls.push(now);
      return { ok: true, json: async () => ({ pulse: 'first' }) };
    },
    () => {
      off = true;
    },
    () => {
      failed = true;
    },
  );
  const sample = (mean, moved = false) =>
    guard.observe({ mean, moved }, now, { videoWidth: 320, videoHeight: 240 }, { x: 0, y: 0, w: 1, h: 1 });
  const flush = () => new Promise((resolve) => setImmediate(resolve));
  const check = (id) => {
    node(id).checked = true;
    node(id).onchange();
  };
  check('#night-torch');
  check('#night-link');
  guard.arm();
  sample(90);
  await flush();
  assert.deepEqual(calls, [], 'no requests in daylight');
  sample(10);
  await flush();
  assert.deepEqual(changes, [true]);
  now = 500;
  assert.equal(sample(105, true), false, 'torch exposure settling');
  now = 5000;
  callback();
  await flush();
  assert.deepEqual(changes, [true, false]);
  now = 5100;
  assert.equal(sample(10, true), false);
  now = 7000;
  sample(10, true);
  now = 7400;
  sample(10, true);
  await flush();
  assert.deepEqual(changes, [true, false], 'cooldown and no replay');
  now = 33000;
  sample(10);
  await flush();
  assert.deepEqual(changes, [true, false], 'same pulse stays consumed');
  now = 34000;
  sample(10, true);
  now = 34500;
  sample(10, true);
  await flush();
  guard.dispose();
  await flush();
  assert.deepEqual(changes, [true, false, true, false], 'release on stop');
  assert.equal(failed || off, false);
  const plain = context.createNightGuard(
    {},
    false,
    null,
    () => {},
    () => {},
  );
  assert(node('#try-light').disabled);
  assert(node('#link-choice').hidden);
  check('#night-ai');
  await flush();
  plain.arm();
  const frame = (mean) =>
    plain.observe(
      { mean, moved: false },
      now,
      { videoWidth: 320, videoHeight: 240 },
      { x: 0, y: 0, w: 1, h: 1 },
    );
  frame(8);
  frame(8);
  assert.equal(frame(90), false);
  now += 900;
  frame(90);
  await flush();
  assert.equal(activated, 1);
  assert.equal(frame(90), true, 'inference after an external light can confirm an event');
  assert.equal(plain.personSeen(), true);
  plain.dispose();

  const day = context.createNightGuard({}, false, null, () => {}, () => {});
  check('#night-ai');
  await flush();
  day.arm();
  const dayFrame = () => day.observe({mean:95,moved:false},now,{videoWidth:320,videoHeight:240},{x:0,y:0,w:1,h:1});
  dayFrame();
  await flush();
  assert.equal(dayFrame(),true,'initial daylight check can see a stationary person');
  assert.equal(day.personSeen(),true);
  assert.equal(dayFrame(),false,'no repeated detection from a stale result');
  assert.equal(day.personSeen(),false);
  day.dispose();

  let sampleAudio,
    volume = 0.01,
    wakes = 0,
    released = false;
  const mic = {
    readyState: 'live',
    addEventListener() {},
    stop() {
      released = true;
    },
  };
  context.navigator.mediaDevices = {
    getUserMedia: async (options) => {
      assert.equal(options.audio, true);
      assert.equal(options.video, false);
      return { getAudioTracks: () => [mic], getTracks: () => [mic] };
    },
  };
  context.window = {
    AudioContext: class {
      state = 'running';
      async resume() {}
      async close() {}
      createAnalyser() {
        return { getFloatTimeDomainData: (buf) => buf.fill(volume) };
      }
      createMediaStreamSource() {
        return { connect() {} };
      }
    },
  };
  context.setInterval = (cb) => {
    sampleAudio = cb;
    return 1;
  };
  context.clearInterval = () => {
    sampleAudio = null;
  };
  const audio = context.createNightGuard(track, false, null, null, assert.fail, () => wakes++);
  check('#night-mic');
  await flush();
  assert(audio.hasSource());
  audio.arm();
  audio.pause();
  for (let n = 0; n < 20; n++) sampleAudio();
  assert.equal(wakes, 0);
  volume = 0.35;
  sampleAudio();
  sampleAudio();
  assert.equal(wakes, 1, 'only loud onset wakes a sleeping camera');
  audio.dispose();
  assert(released);
  assert.equal(sampleAudio, null);
  console.log('PASS: microphone-only wake and release');
  console.log('PASS: scoped night pulse, cooldown, torch cleanup and external-light AI');
}
verifyTorch().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
