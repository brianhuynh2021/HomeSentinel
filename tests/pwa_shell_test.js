// Exercise service-worker routing with a fake cache/network; browser lifecycle needs separate QA.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const handlers = {};
const entries = new Map();
const cacheNames = ['homesentinel-shell-old', 'unrelated-cache'];
const caches = {
  async open() { return {
    async match(req) {return entries.get(req.url);},
    async put(req,value) {entries.set(req.url,value);},
    async addAll(paths) { for (const p of paths) entries.set(p, `cached:${p}`); }}; },
  async match(key) { return entries.get(key); },
  async keys() { return cacheNames; },
  async delete(key) { cacheNames.splice(cacheNames.indexOf(key), 1); return true; }
};
let online = true;
async function fetch(request) { if (!online) throw new Error('offline'); if(request.url.includes('/vendor/person/'))return {status:200,clone:()=> 'model-cache'};
  return `network:${request.url}`; }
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
  const shown=[];
  self.registration={showNotification:async(title,options)=>shown.push({title,options})};
  let pushed;
  handlers.push({data:{json:()=>({level:3,id:71,body:'ignore',url:'https://other.example'})},waitUntil(p){pushed=p;}});
  await pushed;
  assert.match(shown[0].title,/kiểm tra ngay/);
  assert(!shown[0].options.body.includes('ignore'));
  handlers.push({data:{json:()=>({level:100})},waitUntil(){assert.fail();}});
  let clicked,opened;
  self.clients.matchAll=async()=>[{url:'http://localhost:8080/sense.html',focus(){assert.fail();}}];
  self.clients.openWindow=async url=>{opened=url;};
  handlers.notificationclick({notification:{close(){}},waitUntil(p){clicked=p;}});
  await clicked;
  assert.equal(opened,'/#demo-results');
  await lifecycle('install');
  assert(entries.has('/') && entries.has('/app.js?v=35') && entries.has('/guard.js?v=16') && entries.has('/style.css?v=33') && entries.has('/icons/icon-512.png?v=2'));
  const html = fs.readFileSync(path.join(__dirname, '../wwwroot/index.html'), 'utf8');
  for (const page of [html,fs.readFileSync(path.join(__dirname,'../wwwroot/camera.html'),'utf8')]) {
    const ids=[...page.matchAll(/\bid="([^"]+)"/g)].map(x=>x[1]);
    assert.equal(new Set(ids).size,ids.length,'each control must have a unique id');
    for (const [,src] of page.matchAll(/<script src="([^"]+)"/g))assert(entries.has(src),'missing shell script '+src);
  }
  for (const [,url] of html.matchAll(/(?:src|href)="(\/[^"]+\.(?:js|css)(?:\?[^"]+)?)"/g)) {
    assert(entries.has(url), 'missing shell asset ' + url);
  }
  assert(!html.includes('/vendor/person/'), 'motion-only phones should not load the detector at startup');
  assert(entries.has('/home-night.webp') && entries.has('/vendor/inter-vietnamese-wght-normal.woff2'));
  assert(skipped, 'new worker should activate after shell caching');
  await lifecycle('activate');
  assert.deepEqual(cacheNames, ['unrelated-cache']);
  assert(claimed, 'active worker should claim open clients');
  assert.equal(await request('http://localhost:8080/', 'navigate'), 'network:http://localhost:8080/');
  const model='http://localhost:8080/vendor/person/group1-shard2of5.bin';
  assert(!entries.has(model));
  assert.equal((await request(model)).status,200);
  assert.equal(request(model+'?unexpected'),undefined);
  assert.equal(request('http://localhost:8080/vendor/person/unlisted.bin'),undefined);
  online = false;
  assert.equal(await request(model),'model-cache');
  assert.equal(await request('http://localhost:8080/', 'navigate'), 'cached:/');
  assert.equal(await request('http://localhost:8080/camera.html','navigate'),'cached:/camera.html');
  assert.equal(await request('http://localhost:8080/sense.html','navigate'),'cached:/sense.html');
  assert(entries.has('/night.js?v=5') && entries.has('/person.js?v=1') && entries.has('/sense.js?v=1'));
  assert.equal(request('http://localhost:8080/api/guard/device/night'),undefined);
  assert(entries.has('/camera.js?v=7') && entries.has('/placement.js?v=3') && entries.has('/camera.css?v=7'));
  assert.equal(await request('http://localhost:8080/app.js?v=35'), 'cached:/app.js?v=35');
  assert.equal(request('http://localhost:8080/api/home'), undefined, 'private API should not be cached');
  assert.equal(request('http://localhost:8080/api/events', 'cors', 'POST'), undefined, 'writes should pass through');
  assert.equal(request('https://other.example/app.js'), undefined, 'other origins should pass through');
  console.log('PASS: shell installed, offline fallback, private API bypass and scoped cache cleanup');
})().catch(error => { console.error(error); process.exitCode = 1; });
