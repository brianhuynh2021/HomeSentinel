// Synthetic webcam frames only: no physical camera, photo or email account is used.
const assert=require('node:assert/strict');
const fs=require('node:fs');
const vm=require('node:vm');

let now=100000,frame=0;
const elements=new Map(),mail=[],events=[];
let visibilityObserver;
function el(id) {
  if(!elements.has(id)) {
    const element={hidden:false,disabled:false,value:'',textContent:'',className:'',dataset:{},listeners:{},
      addEventListener(type,fn){this.listeners[type]=fn;},querySelector(){return {disabled:false};}};
    elements.set(id,element);
  }
  return elements.get(id);
}
el('#guard-zone').value='gate';el('#guard-video').readyState=2;
el('#guard-schedule-start').value='23:00';el('#guard-schedule-end').value='05:00';
el('#guard-video').videoWidth=640;el('#guard-video').videoHeight=480;
el('#guard-video').play=async()=>{};
const track={readyState:'live',listeners:{},addEventListener(type,fn){this.listeners[type]=fn;},stop(){this.readyState='ended';}};
const stream={getTracks:()=>[track],getVideoTracks:()=>[track]};
function canvas() {return {width:0,height:0,getContext(){return {drawImage(){},getImageData(){const data=new Uint8ClampedArray(64*48*4);data.fill(frame?100:0);return {data};}};},toBlob(cb){cb(new Blob(['synthetic-jpeg'],{type:'image/jpeg'}));}};}
class AudioContext {currentTime=0;destination={};async resume(){}createOscillator(){return {frequency:{setValueAtTime(){}},connect:target=>target,start(){},stop(){}};}createGain(){return {gain:{setValueAtTime(){},exponentialRampToValueAtTime(){}},connect:()=>({})};}}
const document={hidden:false,createElement:canvas,querySelectorAll:()=>[],addEventListener(){}};
const settingsWrites=[];
const context=vm.createContext({$:el,document,window:{AudioContext},navigator:{mediaDevices:{getUserMedia:async()=>stream}},
  IntersectionObserver:class {constructor(callback){this.callback=callback;visibilityObserver=this;}observe(target){assert.equal(target,el('.guard-actions'));}},
  currentRole:'owner',api:async(path,options)=>{if(path==='/api/guard/settings'){if(options?.method==='PUT'){const saved=JSON.parse(options.body).recipientEmails;settingsWrites.push(saved);return {recipientEmails:saved};}return {recipientEmails:['test@example.com'],mailReady:true};}mail.push(path);return {hasPhoto:true};},
  post:async(path,payload)=>{events.push({path,payload});},trackJourney(){},refreshHome(){},loadIncidents(){},
  disablePhoneSchedule(){},stopPhoneCamera(){},setTimeout(){},setInterval:()=>1,clearInterval(){},
  Date:class extends Date {constructor(...args){super(...(args.length?args:[2026,11,5,12,0]));}static now(){return now;}},Blob,crypto:{randomUUID:()=>String(events.length+1)}});
vm.runInContext(fs.readFileSync('wwwroot/guard.js','utf8'),context);
visibilityObserver.callback([{isIntersecting:true}]);
assert.equal(el('#guard-shortcut').hidden,true,'quick action should not duplicate visible controls');
visibilityObserver.callback([{isIntersecting:false}]);
assert.equal(el('#guard-shortcut').hidden,false,'quick action should appear when controls are off screen');
const tick=()=>new Promise(resolve=>setImmediate(resolve));
(async()=>{
  await tick();
  await el('#guard-arm').onclick();
  assert.equal(el('#guard-disarm').hidden,false);
  assert.equal(el('#guard-state-badge').dataset.state,'armed');
  assert.equal(el('#guard-shortcut-action').textContent,'Dừng canh phòng');
  await vm.runInContext('guardSample()',context);
  frame=1;now+=4000;
  await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,1);assert.match(mail[0],/reason=motion&camera=gate/);
  assert.equal(events.filter(e=>e.payload.type==='motion_detected').length,0);
  assert.equal(vm.runInContext('guardSoundTimer',context),null,'motion must not sound the siren');
  track.readyState='ended';track.listeners.ended();await tick();
  assert.equal(mail.length,2);assert.match(mail[1],/reason=camera_lost&camera=gate/);
  assert.notEqual(vm.runInContext('guardSoundTimer',context),null,'camera loss must sound the siren');
  assert.equal(el('#guard-arm').hidden,false);
  assert.equal(el('#guard-state-badge').dataset.state,'alarm');
  assert.equal(el('#guard-shortcut-action').textContent,'Tắt còi');
  el('#guard-shortcut-action').onclick();
  assert.equal(el('#guard-silence').hidden,true);
  track.readyState='live';await el('#guard-arm').onclick();
  el('#guard-shortcut-action').onclick();assert.equal(el('#guard-silence').hidden,true);
  assert.equal(el('#guard-state-badge').dataset.state,'off');
  track.listeners.ended();await tick();assert.equal(mail.length,2);
  vm.runInContext('guardRecipients=[]',context);
  await el('#guard-arm').onclick();
  assert.equal(el('#guard-config').open,true);
  el('#guard-email').value='test@example.com; backup@example.com\nthird@example.com';
  await el('#guard-settings-form').listeners.submit({preventDefault(){},currentTarget:el('#guard-settings-form')});
  assert.deepEqual(settingsWrites[0],['test@example.com','backup@example.com','third@example.com']);
  el('#guard-schedule-start').value='11:00';el('#guard-schedule-end').value='13:00';
  assert.equal(vm.runInContext('withinGuardSchedule({getHours:()=>12,getMinutes:()=>0})',context),true);
  assert.equal(vm.runInContext('withinGuardSchedule({getHours:()=>14,getMinutes:()=>0})',context),false);
  await el('#guard-schedule-enable').onclick();
  assert.equal(el('#guard-schedule-disable').hidden,false);
  assert.equal(el('#guard-state-badge').dataset.state,'armed');
  el('#guard-schedule-end').value='11:30';
  await vm.runInContext('checkGuardSchedule()',context);
  assert.equal(el('#guard-state-badge').dataset.state,'off');
  assert.equal(mail.length,2,'schedule end must stop without an alert');
  el('#guard-schedule-disable').onclick();
  assert.equal(el('#guard-schedule-enable').hidden,false);
  console.log('PASS: multi-email settings, scheduled guard, motion email only, camera-loss siren and safe stop');
})().catch(error=>{console.error(error);process.exitCode=1;});
