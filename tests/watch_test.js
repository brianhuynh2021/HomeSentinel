const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');

const elements = {};
const videos = [];
const stopped = [];
const $ = key => elements[key] ??= {
  style:{}, append(){}, remove(){}, addEventListener(type,fn){this[type]=fn;}
};
const zone = $('#android-zone');
zone.selectedOptions = [{textContent:'Test'}];
const document = {
  createElement: () => ({style:{},append(){},remove(){}}),
  addEventListener(type,fn){this[type]=fn;}
};
class Peer {
  constructor(){ videos.push(this); this.iceGatheringState='complete'; }
  addTransceiver(kind, options){assert.equal(kind,'video');assert.equal(options.direction,'recvonly');}
  async createOffer(){return {sdp:'offer'};}
  async setLocalDescription(value){this.localDescription=value;}
  async setRemoteDescription(value){this.remoteDescription=value;}
  close(){this.closed=true;}
}
const ctx = {
  $,document,window:$('window'),currentRole:'owner',sessionStorage:{getItem:()=> 'session'},
  RTCPeerConnection:Peer, setTimeout:()=>1,clearTimeout(){},
  async post(path,msg){
    if(msg.stop){stopped.push(msg.id);return {};}
    if(msg.sdp)return {id:path.split('/').pop()};
    return msg.id ? {sdp:'answer'} : {ice:[]};
  }
};
vm.runInNewContext(fs.readFileSync('wwwroot/watch.js','utf8'),ctx);
(async()=>{
  for(const key of ['front','front','back']){
    zone.value=key;
    await $('#watch-zone').onclick();
  }
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(videos.length,2);
  assert.ok(videos.every(v=>v.remoteDescription.sdp==='answer'));
  document.hidden=true;
  document.visibilitychange();
  assert.ok(videos.every(v=>v.closed));
  assert.deepEqual(stopped,['front','back']);
  console.log('Two viewers and visibility cleanup passed');
})().catch(error=>{console.error(error);process.exitCode=1;});
