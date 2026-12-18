const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const nodes = new Map();
function el(id) { if (!nodes.has(id)) nodes.set(id,{value:'',hidden:false,disabled:false,open:true,textContent:'',innerHTML:'',style:{},listeners:{},replaceChildren(){this.innerHTML='';},addEventListener(type,fn){this.listeners[type]=fn;}});return nodes.get(id); }
el('#android-server').value='https://192.168.1.20:8443';el('#android-zone').value='front';
const calls=[], intervals=[];
const ctx = {
  $:el, URL, URLSearchParams, Date, currentRole:'owner', location:{protocol:'https:',origin:'https://192.168.1.20:8443'},
  document:{hidden:false,addEventListener(){}},confirm:()=>true,
  setInterval:fn=>{intervals.push(fn);return intervals.length;},clearInterval(){},
  post:async path=>{calls.push(path);return {code:'a'.repeat(48),expiresAt:new Date(Date.now()+300000).toISOString()};},
  api:async(path,options)=>{calls.push(path+':'+(options?.method||'GET'));return path==='/api/guard/devices'?[{cameraId:'front',state:'watching',online:false,lastSeen:null,lastFrame:null,torch:true,batteryPercent:50}]:{};},
  qrcode:()=>({addData(value){assert(value.startsWith('homesentinel://pair?'));assert(value.includes('camera=front'));},make(){},createSvgTag(){return '<svg></svg>';}})
};
vm.runInNewContext(fs.readFileSync('wwwroot/native-guard.js','utf8'),ctx);
(async()=>{
  await el('#android-pair').onclick();assert.equal(el('#android-pair-qr').hidden,false);assert.equal(el('#android-pair-qr').innerHTML,'<svg></svg>');
  await el('#android-refresh').onclick();assert(el('#android-device-status').textContent.includes('Mất trạng thái'),'stale heartbeat must not appear armed');
  const originalApi=ctx.api;
  ctx.api=async()=>[{state:'waiting',online:true,cameraId:'gate',batteryPercent:43,reserveMinutes:82}];
  await el('#android-refresh').onclick();
  assert.match(el('#android-device-status').textContent,/Đang chờ tín hiệu · Camera đã tắt/);
  assert.match(el('#android-device-status').textContent,/82 phút tới 20%/);
  ctx.api=originalApi;
  await el('#android-cancel-pair').onclick();assert.equal(el('#android-pair-qr').hidden,true);assert(calls.some(x=>x.endsWith('/pairing:DELETE')));
  const before=calls.length;el('#android-server').value='http://192.168.1.20';await el('#android-pair').onclick();assert.equal(calls.length,before,'HTTP must not generate a pairing code');
  el('#android-server').value='https://localhost';await el('#android-pair').onclick();assert.equal(calls.length,before,'localhost is not a phone server');
  ctx.currentRole='viewer';await el('#android-pair').onclick();assert.equal(calls.length,before,'viewer must not provision');
  ctx.currentRole='owner';el('#android-server').value='https://192.168.1.20:8443';
  let release,requests=0;ctx.post=async()=>{requests++;return new Promise(resolve=>release=resolve);};
  const pending=el('#android-pair').onclick();
  for(let i=0;i<5;i++)await Promise.resolve();
  await el('#android-refresh').onclick();assert.equal(el('#android-pair').disabled,true,'refresh must not enable a pairing in flight');
  await el('#android-pair').onclick();assert.equal(requests,1,'double click must not invalidate the first QR');
  release({code:'b'.repeat(48),expiresAt:new Date(Date.now()+300000).toISOString()});await pending;
  console.log('PASS: QR pairing, cancellation, HTTPS/LAN validation, viewer restriction and stale-device status');
})().catch(error=>{console.error(error);process.exitCode=1;});
