// An older API ignores the new query parameter during a rolling update.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const source = fs.readFileSync('wwwroot/app.js','utf8');
const elements = new Map();
function element(id) {
  if (!elements.has(id)) elements.set(id, { value:'', textContent:'', innerHTML:'',
    addEventListener(){}, insertAdjacentHTML(_, html){ this.innerHTML += html; } });
  return elements.get(id);
}
let legacy = false;
const requests = [];
const ctx = vm.createContext({$:element, URLSearchParams, homeTypes:{}, esc:String,
  async api(path) {
    const params = new URL(path,'http://localhost').searchParams;
    requests.push(params);
    return {items:[{eventId:'a',type:'synthetic',occurredAt:'2026-01-01T00:00:00Z'}],
      nextAt:'2026-01-01T00:00:00Z', nextId:'a', since:legacy ? undefined : params.get('since')};
  }});
vm.runInContext(source.slice(source.indexOf('let incidentCursor'),source.indexOf("$('#home-reload')")),ctx);
(async()=>{
  element('#incident-period').value='24';
  await ctx.loadIncidents();
  assert.equal(element('#incident-more').hidden,false);
  await ctx.loadIncidents(true);
  assert.equal(requests[0].get('since'), requests[1].get('since'));
  assert.equal(requests[1].get('beforeId'),'a');
  legacy=true;
  await ctx.loadIncidents();
  assert.equal(element('#incident-more').hidden,true);
  assert.match(element('#incident-message').textContent,/chưa hỗ trợ/);
  element('#incident-period').value='';
  await ctx.loadIncidents();
  assert.equal(requests.at(-1).has('since'),false);
  assert.equal(element('#incident-message').textContent,'');
  console.log('PASS: history cursor keeps the interval and handles API rollback');
})().catch(error=>{console.error(error);process.exitCode=1;});
