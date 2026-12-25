// Browser-independent regression tests for concurrent authentication and cancellation.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const source = fs.readFileSync('wwwroot/app.js', 'utf8').split('const post =')[0];
function fixture(hostname='localhost') {
  const values = new Map(), elements = new Map();
  const storage = {getItem: k => values.get(k) ?? null, setItem: (k,v) => values.set(k,String(v)), removeItem: k => values.delete(k)};
  function element(id) {
    if (!elements.has(id)) {
      const listeners = new Map();
      elements.set(id, {value:'', textContent:'', hidden:false, disabled:false, open:false, shown:0,
        addEventListener: (name,fn) => listeners.set(name,fn), removeEventListener: (name,fn) => {if(listeners.get(name)===fn)listeners.delete(name);},
        async dispatch(name) {const fn=listeners.get(name);if(fn)await fn({preventDefault(){}});},
        showModal() {this.open=true;this.shown++;}, close() {this.open=false;}});
    }
    return elements.get(id);
  }
  let authCalls=0, valid=true, writes=0;
  const response=(status,data)=>({status,ok:status>=200&&status<300,headers:{get:()=>null},json:async()=>data,text:async()=>JSON.stringify(data)});
  async function fetch(url,options={}) {
    if(url==='/api/auth/login'){authCalls++;return valid?response(200,{accessToken:'test-token',user:{username:'demo',role:'owner'}}):response(401,{});}
    if (options.method === 'PUT' && options.headers?.Authorization === 'Bearer test-token') writes++;
    return options.headers?.Authorization==='Bearer test-token'?response(200,{ok:true}):response(401,{});
  }
  const context=vm.createContext({document:{querySelector:element},sessionStorage:storage,location:{hostname,reload(){}},fetch,JSON,Error,Promise});
  vm.runInContext(source,context);
  return {context,element,storage,setValid:v=>{valid=v;},authCalls:()=>authCalls,writes:()=>writes};
}
const tick=()=>new Promise(resolve=>setImmediate(resolve));
(async()=>{
  const guard=fixture();
  guard.context.emailGuardActive=()=>true;
  await assert.rejects(vm.runInContext("api('/api/home')",guard.context),/Canh qua email/);
  assert.equal(guard.element('#login-dialog').shown,0);
  const f=fixture();
  const one=vm.runInContext("api('/api/home')",f.context), two=vm.runInContext("api('/api/gateway/status')",f.context);
  await tick();assert.equal(f.element('#login-dialog').shown,1,'concurrent 401 responses should share one dialog');
  assert.equal(f.element('#login-password').value,'local-demo-change-me','localhost should prefill the demo password');
  await f.element('#toggle-password').dispatch('click');
  assert.equal(f.element('#login-password').type,'text');
  f.element('#login-password').value='synthetic';await f.element('#login-form').dispatch('submit');
  assert.equal((await one).ok,true);assert.equal((await two).ok,true);assert.equal(f.authCalls(),1);
  assert.equal(f.element('#login-password').value,'','password should be cleared after submission');
  assert.equal(f.element('#login-password').type,'password');
  const expired=fixture();
  expired.storage.setItem('homesentinel-auth','expired');
  const stopped=assert.rejects(vm.runInContext("api('/api/home/rule',{method:'PUT'})",expired.context),/thực hiện lại/);
  await tick();
  await expired.element('#login-form').dispatch('submit');
  await stopped;
  assert.equal(expired.writes(),0);
  await vm.runInContext("api('/api/home/rule',{method:'PUT'})",expired.context);
  assert.equal(expired.writes(),1);
  const remote=fixture('192.168.1.10');const remoteLogin=vm.runInContext('loginUser()',remote.context);await tick();
  assert.equal(remote.element('#login-password').value,'','non-localhost must not prefill the demo password');
  const remoteRejected=assert.rejects(remoteLogin,/đăng nhập/);await remote.element('#login-cancel').dispatch('click');await remoteRejected;
  const c=fixture();const pending=vm.runInContext("api('/api/home')",c.context);await tick();
  const rejected=assert.rejects(pending,/đăng nhập/);await c.element('#login-cancel').dispatch('click');await rejected;
  await assert.rejects(vm.runInContext("api('/api/home')",c.context),/đăng nhập/);
  assert.equal(c.element('#login-dialog').shown,1,'polling must not reopen a cancelled dialog');
  const retry=vm.runInContext('loginUser(true)',c.context);await tick();assert.equal(c.element('#login-dialog').shown,2);
  c.setValid(false);await c.element('#login-form').dispatch('submit');assert.equal(c.element('#login-error').hidden,false);
  c.setValid(true);c.element('#login-password').value='synthetic';await c.element('#login-form').dispatch('submit');await retry;
  assert.equal(c.authCalls(),2);assert.equal(c.element('#login-dialog').open,false);
  console.log('PASS: shared sign-in, cancellation, retry and password cleanup');
})().catch(error=>{console.error(error);process.exitCode=1;});
