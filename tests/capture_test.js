const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const video = {videoWidth: 1280, videoHeight: 720};
const region = {x: .25,y: .5,w: .5,h: .25};
const draws = [], uploads = [], notes = [], output = {};
let complete, tracksClosed = 0, now = 10000;
const canvas = {
  getContext: () => ({drawImage: (...args) => draws.push(args)}),
  toBlob: f => f(new Blob(['jpg'])),
  captureStream: () => ({getTracks: () => [{stop(){ tracksClosed++; }}]})
};
const ctx = vm.createContext({
  window:{}, AbortController, Blob, performance:{now:()=>now},
  document:{querySelector:()=>output,createElement:()=>canvas},
  setInterval,clearInterval,setTimeout,clearTimeout
});
vm.runInContext(fs.readFileSync('wwwroot/capture.js','utf8'),ctx);
const camera = ctx.incidentCapture();
const upload = async (photo,clip,signal,reason) => {uploads.push({photo,clip,reason});return {ok:true}};
const capture = reason => camera.save(video,region,reason,upload,text=>notes.push(text));
(async () => {
  await capture('motion_detected');
  assert.deepEqual(draws[0], [video,320,360,640,180,0,0,640,180]);
  assert.equal(uploads[0].clip,null,'JPEG fallback without MediaRecorder');
  await capture('motion_detected');
  assert.equal(uploads.length,1);
  ctx.MediaRecorder = ctx.window.MediaRecorder = class {
    static isTypeSupported(t){return t==='video/webm';}
    start(){complete=()=>{this.ondataavailable({data:new Blob(['clip'])});this.onstop()};}
  };
  const urgent = capture('asset_motion');
  await Promise.resolve();
  await capture('camera_moved');
  complete();
  await urgent;
  assert.equal(uploads[1].reason,'camera_moved');
  assert.equal(uploads[1].clip.type,'video/webm');
  assert.equal(tracksClosed,1);
  now += 31000;
  const canceled = capture('person_seen');
  await Promise.resolve();
  camera.cancel();
  await canceled;
  complete();
  assert.equal(uploads.length,2,'cancelled clip must not upload');
  assert.equal(tracksClosed,2);
  assert.equal(notes.length,2);
  console.log('PASS: cropped evidence, JPEG fallback, cooldown, silent recording and cancellation');
})().catch(error=>{console.error(error);process.exitCode=1});
