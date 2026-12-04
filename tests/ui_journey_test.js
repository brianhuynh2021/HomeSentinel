// Verify vehicle-enrichment states and retry permissions without a live browser or backend.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const all = fs.readFileSync('wwwroot/app.js', 'utf8');
const source = all.slice(all.indexOf('// Follow one locally saved event'), all.indexOf('// Video stays in the browser'));
function fixture(role) {
  const elements=new Map(), storage=new Map();
  function element(id) {
    if(!elements.has(id)) {
      const listeners=new Map();
      elements.set(id,{hidden:false,disabled:false,textContent:'',className:'',classList:{add(){},remove(){},toggle(){}},
        addEventListener:(type,fn)=>listeners.set(type,fn),async click(){await listeners.get('click')();}});
    }
    return elements.get(id);
  }
  let status='failed', posts=0;
  const response=(code,data)=>({ok:code>=200&&code<300,status:code,json:async()=>data});
  async function fetch(path) {
    if(path.startsWith('/api/gateway/events/'))return response(200,{state:'published'});
    if(path.startsWith('/api/vehicles/events/'))return response(200,{status,vehicleClass:status==='completed'?'simulated-car':null});
    if(path.startsWith('/api/events/'))return response(200,{status:'processed'});
    throw new Error('unexpected request');
  }
  async function post(path) {assert.match(path,/\/retry$/);posts++;status='completed';return {status:'pending'};}
  const context=vm.createContext({$:element,currentRole:role,sessionStorage:{getItem:k=>storage.get(k)||null,setItem:(k,v)=>storage.set(k,v),removeItem:k=>storage.delete(k)},authHeaders:()=>({}),fetch,post,encodeURIComponent,Promise});
  vm.runInContext(source,context);
  return {context,element,posts:()=>posts};
}
const tick=()=>new Promise(resolve=>setImmediate(resolve));
(async()=>{
  const owner=fixture('owner');vm.runInContext("trackJourney('event-1','vehicle_detected_synthetic')",owner.context);await tick();
  assert.equal(owner.element('#retry-enrichment').hidden,false);
  assert.match(owner.element('#journey-enrichment').textContent,/thất bại|Không thể xử lý/);
  await owner.element('#retry-enrichment').click();await tick();
  assert.equal(owner.posts(),1);assert.equal(owner.element('#retry-enrichment').hidden,true);
  assert.match(owner.element('#journey-enrichment').textContent,/Kết quả giả lập/);
  const viewer=fixture('viewer');vm.runInContext("trackJourney('event-2','vehicle_detected_synthetic')",viewer.context);await tick();
  assert.equal(viewer.element('#retry-enrichment').hidden,true);
  const other=fixture('owner');vm.runInContext("trackJourney('event-3','heartbeat')",other.context);await tick();
  assert.equal(other.element('#journey-enrichment').hidden,true);assert.equal(other.element('#retry-enrichment').hidden,true);
  console.log('PASS: synthetic journey failure, retry, viewer permissions and non-vehicle state');
})().catch(error=>{console.error(error);process.exitCode=1;});
