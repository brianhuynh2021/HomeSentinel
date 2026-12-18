// Only grant-scoped event requests may follow the initial owner invitation.
const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const flush = () => new Promise(resolve => setImmediate(resolve));
const calls = [];
let tick, rejected = false, pulses = 0, message;
const sandbox = vm.createContext({
  setTimeout, clearTimeout, AbortController,
  setInterval(cb) { tick = cb; return 42; },
  clearInterval() { tick = null; },
  async fetch(path, options) {
    calls.push([path,options.headers.Authorization,options.body]);
    assert.equal(options.redirect,'error');
    assert.equal(options.credentials,'omit');
    return {ok:!rejected,status:rejected ? 401 : 200, json:async()=>({
      secret:path.includes('invite') ? 'one-use' : 'scoped',
      pulse:'one'
    })};
  }
});
vm.runInContext(fs.readFileSync('wwwroot/laptop.js','utf8'),sandbox);
(async () => {
  const link = sandbox.laptopLink('front','owner',()=>pulses++,text=>message=text);
  await flush();
  assert.equal(calls[0][0],'/api/guard/quick-camera/zones/front/invite?laptop=1');
  assert.deepEqual(calls.map(row=>row[1]),['Bearer owner','Camera one-use','Camera scoped']);
  assert.equal(pulses,1);
  await tick();
  await link.send('person_seen');
  assert.equal(pulses,1,'deduplicate overlapping windows');
  assert.deepEqual(calls.at(-1),['/api/guard/quick-camera/signal?laptop=1','Camera scoped','{"type":"person_seen"}']);
  rejected = true;
  await tick();
  assert.equal(tick,null);
  assert.match(message,/hết quyền/);
  const before = calls.length;
  await link.send('person_seen');
  assert.equal(calls.length,before);
  rejected = false;
  const cancelled = sandbox.laptopLink('gate','owner',()=>assert.fail(),()=>{});
  cancelled.close();
  await flush();
  assert.equal(calls.length,before+1,'no claim after stopping');
  console.log('PASS: laptop invitation, scope, pulse deduplication, revoke and cancellation');
})().catch(error => { console.error(error); process.exitCode=1; });
