// Synthetic webcam frames only: no physical camera, photo or email account is used.
const assert=require('node:assert/strict');
const fs=require('node:fs');
const vm=require('node:vm');

let now=100000,frame=0,person=false,personSize=100;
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
const pendingTimers=[];
function armTimer(fn){return pendingTimers.push(fn);}
function dropTimer(id){if(id)pendingTimers[id-1]=null;}
async function flushTimers(){
  for(let guard=0;guard<12 && pendingTimers.some(Boolean);guard++){
    const batch=pendingTimers.splice(0,pendingTimers.length);
    for(const fn of batch) if(typeof fn==='function') await fn();
    await new Promise(resolve=>setImmediate(resolve));
  }
}
const context=vm.createContext({$:el,document,window:{AudioContext,cocoSsd:{load:async()=>({detect:async()=>person?[{class:"person",score:.9,bbox:[0,0,personSize,personSize]}]:[]})}},navigator:{mediaDevices:{getUserMedia:async()=>stream}},
  IntersectionObserver:class {constructor(callback){this.callback=callback;visibilityObserver=this;}observe(target){assert.equal(target,el('.guard-actions'));}},
  currentRole:'owner',api:async(path,options)=>{if(path==='/api/guard/settings'){if(options?.method==='PUT'){const saved=JSON.parse(options.body).recipientEmails;settingsWrites.push(saved);return {recipientEmails:saved};}return {recipientEmails:['test@example.com'],mailReady:true};}mail.push(path);return {hasPhoto:true};},
  post:async(path,payload)=>{events.push({path,payload});},trackJourney(){},refreshHome(){},loadIncidents(){},
  disablePhoneSchedule(){},stopPhoneCamera(){},setTimeout:armTimer,clearTimeout:dropTimer,setInterval:()=>1,clearInterval(){},
  Date:class extends Date {constructor(...args){super(...(args.length?args:[2026,11,5,12,0]));}static now(){return now;}},Blob,crypto:{randomUUID:()=>'00000000-0000-4000-8000-'+String(events.length+1).padStart(12,'0')}});
context.performance={now:()=>now};
context.window.addEventListener=()=>{};
const accountApi=context.api,revoked=[];
let issued=0;
context.api=async(path,options)=>{
  if(path==='/api/guard/watch-start/gate')
    return {token:'camera-'+(++issued),expiresAt:new Date(now+43200000).toISOString()};
  assert.ok(!path.includes('photo'),'email must not depend on portal auth');
  return accountApi(path,options);
};
let fetchFailsLeft=0, fetchStatus=502;
function acceptedPhotos(){return mail.filter(item=>String(item).startsWith('/api/guard/watch-photo'));}
context.fetch=async(path,options)=>{
  assert.equal(options.headers.Authorization,'Guard camera-'+issued);
  if(path==='/api/guard/watch-stop')revoked.push(issued);
  else {
    assert.ok(path.startsWith('/api/guard/watch-photo?'));
    if(options.headers['X-Guard-Event-ID'])assert.match(options.headers['X-Guard-Event-ID'],/^[0-9a-f-]{36}$/i);
    if(fetchFailsLeft>0){fetchFailsLeft--;mail.push('FAIL '+path);return {ok:false,status:fetchStatus,headers:{get:()=>'1'},json:async()=>({message:'SMTP down'})};}
    mail.push(path);
  }
  return {ok:true,status:200,headers:{get:()=>null},json:async()=>({sent:true,hasPhoto:true,status:'sent'})};
};
vm.runInContext(fs.readFileSync('wwwroot/detection.js','utf8'),context);
vm.runInContext(fs.readFileSync('wwwroot/person.js','utf8'),context);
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
  await tick();
  frame=1;now+=16*60000;
  await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,0,'movement without a person should not send mail');
  assert.equal(events.filter(e=>e.payload.type==='motion_detected').length,0);
  assert.equal(vm.runInContext('guardSoundTimer',context),null,'motion must not sound the siren');
  track.readyState='ended';track.listeners.ended();await flushTimers();await tick();
  assert.equal(mail.length,1);assert.match(mail[0],/reason=camera_lost&camera=gate/);
  assert.notEqual(vm.runInContext('guardSoundTimer',context),null,'camera loss must sound the siren');
  assert.equal(el('#guard-arm').hidden,false);
  assert.equal(el('#guard-state-badge').dataset.state,'alarm');
  assert.equal(el('#guard-shortcut-action').textContent,'Tắt còi');
  el('#guard-shortcut-action').onclick();
  assert.equal(el('#guard-silence').hidden,true);
  track.readyState='live';person=true;await el('#guard-arm').onclick();await tick();
  assert.equal(mail.length,2);assert.match(mail[1],/reason=person/,'person already in view should trigger immediately');
  now+=3000;await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,2,'a person remaining still should not cause repeated emails');
  frame=0;now+=3000;await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,3);assert.match(mail[2],/reason=person_approaching/);
  frame=1;now+=1000;await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,3,'followups respect the three second interval');
  frame=0;now+=2000;await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,4,'continued movement produces another photo');
  now+=3000;await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,4,'stationary person must not repeat alerts');
  person=false;now+=6000;await vm.runInContext('guardSample()',context);await tick();
  person=true;now+=1000;await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,5,'a new appearance after absence should alert');
  for(let i=0;i<65;i++){now+=1000;await vm.runInContext('guardSample()',context);}
  const linger=events.filter(e=>e.payload.type==='person_lingering');
  assert.equal(linger.length,1);
  assert.equal(linger[0].payload.durationSeconds,60);
  assert.equal(linger[0].payload.cameraId,'gate');
  assert.equal(mail.length,5,'lingering should not send extra email');
  el('#guard-shortcut-action').onclick();assert.equal(el('#guard-silence').hidden,true);
  assert.equal(el('#guard-state-badge').dataset.state,'off');
  track.listeners.ended();await tick();assert.equal(mail.length,5);
  assert.deepEqual(revoked,[1,2]);
  vm.runInContext('guardRecipients=[]',context);
  await el('#guard-arm').onclick();
  assert.equal(el('#guard-config').open,true);
  el('#guard-email').value='test@example.com; backup@example.com\nthird@example.com';
  await el('#guard-settings-form').listeners.submit({preventDefault(){},currentTarget:el('#guard-settings-form')});
  assert.deepEqual(settingsWrites[0],['test@example.com','backup@example.com','third@example.com']);
  el('#guard-schedule-start').value='11:00';el('#guard-schedule-end').value='13:00';
  assert.equal(vm.runInContext('withinGuardSchedule({getHours:()=>12,getMinutes:()=>0})',context),true);
  assert.equal(vm.runInContext('withinGuardSchedule({getHours:()=>14,getMinutes:()=>0})',context),false);
  track.readyState='live';
  await el('#guard-schedule-enable').onclick();await tick();
  assert.equal(el('#guard-schedule-disable').hidden,false);
  assert.equal(el('#guard-state-badge').dataset.state,'armed');
  el('#guard-schedule-end').value='11:30';
  await vm.runInContext('checkGuardSchedule()',context);
  assert.equal(el('#guard-state-badge').dataset.state,'off');
  assert.equal(mail.length,6,'schedule end must stop without an alert');
  el('#guard-schedule-disable').onclick();
  assert.equal(el('#guard-schedule-enable').hidden,false);
  track.readyState='live';
  await el('#guard-arm').onclick();await tick();
  const count=mail.length;
  now+=43200000;
  await vm.runInContext('guardSample()',context);await tick();
  assert.equal(mail.length,count);
  assert.equal(el('#guard-state-badge').dataset.state,'off');
  assert.equal(revoked.at(-1),issued);
  const beforeRetry=acceptedPhotos().length;
  fetchFailsLeft=1;fetchStatus=502;person=true;track.readyState='live';
  await el('#guard-arm').onclick();await tick();await flushTimers();
  const retried=acceptedPhotos().slice(beforeRetry).filter(item=>item.includes('reason=person'));
  assert.equal(retried.length,1,'SMTP 502 while the person remains must be retried once and then accepted');
  assert.equal(vm.runInContext('guardPersonAlerted',context),true);
  assert.equal(el('#guard-state-badge').dataset.state,'armed');
  person=false;now+=6000;await vm.runInContext('guardSample()',context);await tick();
  const beforePermanent=mail.length;
  fetchFailsLeft=1;fetchStatus=400;person=true;now+=1000;
  await vm.runInContext('guardSample()',context);await tick();await flushTimers();
  assert.equal(acceptedPhotos().length,retried.length+beforeRetry,'invalid alert data must not be retried');
  assert.ok(mail.length>beforePermanent);
  el('#guard-disarm').onclick();await tick();
  console.log('PASS: person movement alerts, stationary and absence handling, scheduling and camera loss');
})().catch(error=>{console.error(error);process.exitCode=1;});
