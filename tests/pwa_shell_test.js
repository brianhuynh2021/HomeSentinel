// Exercise service-worker routing with a fake cache/network; browser lifecycle needs separate QA.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const handlers = {};
const entries = new Map();
const cacheNames = ['homesentinel-shell-old', 'unrelated-cache'];
const caches = {
  async open() { return {async addAll(paths) { for (const p of paths) entries.set(p, `cached:${p}`); }}; },
  async match(key) { return entries.get(key); },
  async keys() { return cacheNames; },
  async delete(key) { cacheNames.splice(cacheNames.indexOf(key), 1); return true; }
};
let online = true;
async function fetch(request) { if (!online) throw new Error('offline'); return `network:${request.url}`; }
let skipped = false, claimed = false;
const self = {location: {origin: 'http://localhost:8080'}, skipWaiting: async () => { skipped = true; }, clients: {claim: async () => { claimed = true; }}, addEventListener(type, cb) { handlers[type] = cb; }};
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../wwwroot/sw.js'), 'utf8'), {self, caches, fetch, URL});
async function lifecycle(type) { let work; handlers[type]({waitUntil(promise) { work = promise; }}); await work; }
function request(url, mode='cors', method='GET') {
  let result;
  handlers.fetch({request: {url, mode, method}, respondWith(promise) {result = promise;}});
  return result;
}
(async () => {
  await lifecycle('install');
  assert(entries.has('/') && entries.has('/app.js?v=24') && entries.has('/guard.js?v=4') && entries.has('/style.css?v=23') && entries.has('/icons/icon-512.png?v=2'));
  assert(skipped, 'new worker should activate after shell caching');
  await lifecycle('activate');
  assert.deepEqual(cacheNames, ['unrelated-cache']);
  assert(claimed, 'active worker should claim open clients');
  assert.equal(await request('http://localhost:8080/', 'navigate'), 'network:http://localhost:8080/');
  online = false;
  assert.equal(await request('http://localhost:8080/', 'navigate'), 'cached:/');
  assert.equal(await request('http://localhost:8080/app.js?v=24'), 'cached:/app.js?v=24');
  assert.equal(request('http://localhost:8080/api/home'), undefined, 'private API should not be cached');
  assert.equal(request('http://localhost:8080/api/events', 'cors', 'POST'), undefined, 'writes should pass through');
  assert.equal(request('https://other.example/app.js'), undefined, 'other origins should pass through');
  console.log('PASS: shell installed, offline fallback, private API bypass and scoped cache cleanup');
})().catch(error => { console.error(error); process.exitCode = 1; });
