const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const ctx = vm.createContext({});
vm.runInContext(fs.readFileSync('wwwroot/detection.js', 'utf8'), ctx);
function fixture(mode) {
  const detector = ctx.createVibrationDetector(mode);
  let time = 0;
  const hits = [];
  function sample(x=0,z=9.8,dt=50) {
    time+=dt;
    const result=detector.sample({x,y:0,z},time);
    if(result?.triggered) hits.push(time);
    return result;
  }
  function calibrate() {
    assert.equal(detector.sample({x:null,y:0,z:9.8},0),null);
    for(let i=0;i<60;i++) assert.equal(sample(i%2?.04:-.04).ready,false);
    assert.equal(sample().ready,true);
  }
  return {sample,hits,calibrate};
}
const door=fixture('door');
door.calibrate();
for(let i=0;i<100;i++)door.sample(Math.sin(i)*.15);
door.sample(4);
for(let i=0;i<65;i++)door.sample();
assert.equal(door.hits.length,0,'noise and isolated knocks');
for(let i=0;i<5;i++){door.sample(3);for(let j=0;j<8;j++)door.sample();}
assert.equal(door.hits.length,1,'two distinct knocks, rate limited');
const vehicle=fixture('vehicle');
vehicle.calibrate();
vehicle.sample(6);
for(let i=0;i<30;i++)vehicle.sample();
assert.equal(vehicle.hits.length,0,'brief impact');
for(let i=0;i<750;i++)vehicle.sample(4,9);
assert.equal(vehicle.hits.length,1,'persistent tilt reports once');
for(let i=0;i<25;i++)vehicle.sample();
for(let i=0;i<40;i++)vehicle.sample(i%2?2:-2);
assert.equal(vehicle.hits.length,2,'sustained movement after return to rest');
const unstable=fixture('door');
for(let i=0;i<120;i++)assert.equal(unstable.sample(i%2?3:-3).ready,false);
const presence=ctx.createPresenceDetector();
for(let i=0;i<60;i++)assert.equal(presence(i!==25,i*1000),0);
assert.equal(presence(true,60000),60);
assert.equal(presence(true,61000),0);
assert.equal(presence(true,130000),0,'missing frames cannot count as continuous presence');
for(let i=131;i<=191;i++)assert.equal(presence(i<150||i>=156,i*1000),0);
assert.equal(presence(true,192000),0);
console.log('PASS: calibration, noise, repeated impacts, sustained motion, tilt latch, presence and gaps');

// Browser lifecycle with synthetic permission prompts and no physical device.
const elements = new Map();
const listeners = new Map();
function element(id) {
  if (!elements.has(id)) elements.set(id, {
    open:true, hidden:false, value:'', textContent:'',
    selectedOptions:[{textContent:'Cổng'}],
    addEventListener(name, handler){listeners.set(name,handler);}
  });
  return elements.get(id);
}
let clock=0, timer=null, prompts=0, permission='denied';
const posted=[];
const browser = {
  isSecureContext:true,
  DeviceMotionEvent:{requestPermission(){prompts++;return permission;}},
  addEventListener(name, handler){ listeners.set(name,handler); },
  removeEventListener(name, handler){ if(listeners.get(name)===handler)listeners.delete(name); }
};
Object.assign(ctx,{
  window:browser, DeviceMotionEvent:browser.DeviceMotionEvent, document:element('document'), $:element,
  authSuspended:false, currentRole:'viewer', sessionStorage:{getItem:()=> 'test'},
  performance:{now:()=>clock}, crypto:{randomUUID:()=> 'synthetic'},
  setInterval:fn=>timer=fn, clearInterval:()=>{timer=null;},
  homeTypes:{door_vibration:'Cửa rung'}, post:async (path,event)=>posted.push({path,event})
});
vm.runInContext(fs.readFileSync('wwwroot/sensor.js','utf8'),ctx);
(async()=>{
  const start=element('#sensor-start'), stop=element('#sensor-stop');
  element('#sensor-zone').value='gate';
  element('#sensor-mode').value='door';
  await start.onclick();
  assert.equal(prompts,0,'viewers cannot request access');
  ctx.currentRole='member';
  await start.onclick();
  assert.equal(prompts,1);
  assert.equal(listeners.has('devicemotion'),false,'no access when denied');
  let grant;
  permission=new Promise(resolve=>{grant=resolve;});
  const pending=start.onclick();
  stop.onclick();
  grant('granted');
  await pending;
  assert.equal(listeners.has('devicemotion'),false,'late permission cannot restart monitoring');
  await start.onclick();
  clock+=6000;
  timer();
  assert.equal(timer,null,'no valid data should stop monitoring');
  await start.onclick();
  const read=listeners.get('devicemotion');
  const push=(x=0)=>{clock+=50;read({accelerationIncludingGravity:{x,y:0,z:9.81}});};
  for(let i=0;i<65;i++)push();
  push(3);
  for(let i=0;i<8;i++)push();
  push(4);
  assert.equal(posted.length,1);
  assert.equal(posted[0].path,'/api/guard/night/sensor');
  assert.equal(posted[0].event.type,'door_vibration');
  assert.equal(posted[0].event.cameraId,'gate');
  assert.deepEqual(Object.keys(posted[0].event).sort(),['cameraId','type']);
  ctx.document.hidden=true;
  listeners.get('visibilitychange')();
  assert.equal(listeners.has('devicemotion'),false);
  assert.equal(timer,null);
  ctx.document.hidden=false;
  await start.onclick();
  ctx.stopSensorOnAuth();
  assert.equal(listeners.has('devicemotion'),false);
  assert.equal(stop.hidden,true);
  console.log('PASS: permission, cancellation, missing readings, metadata only, visibility and authentication cleanup');
})().catch(error=>{console.error(error);process.exitCode=1;});
