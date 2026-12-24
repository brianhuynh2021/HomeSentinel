const CACHE = 'homesentinel-shell-v53';
const MODEL = 'homesentinel-person-v1';
const PERSON = /^\/vendor\/person\/(?:tf\.min\.js|coco-ssd\.min\.js|model\.json|group1-shard[1-5]of5\.bin)$/;
async function modelAsset(request) {
  const cache = await caches.open(MODEL).catch(() => null);
  const hit = await cache?.match(request).catch(() => null);
  if (hit) return hit;
  const response = await fetch(request);
  if (cache && response.status === 200 && !response.redirected)
    await cache.put(request,response.clone()).catch(() => {});
  return response;
}
const SHELL = ['/', '/style.css?v=36', '/app.js?v=38', '/guard.js?v=16', '/icons/icon-192.png?v=2', '/icons/icon-512.png?v=2', '/manifest.webmanifest', '/vendor/qrcode.js', '/native-guard.js?v=2', '/watch.js', '/push.js?v=1', '/capture.js?v=2', '/evidence.js?v=3',
  '/sense.html', '/sense.js?v=1', '/person.js?v=1', '/night.js?v=5', '/laptop.js?v=1', '/camera.html', '/camera.css?v=7', '/camera.js?v=7', '/placement.js?v=3', '/sensor.js?v=2', '/detection.js?v=1', '/home-night.webp', '/vendor/inter-latin-wght-normal.woff2', '/vendor/inter-vietnamese-wght-normal.woff2'];
self.addEventListener('install', event => event.waitUntil(caches.open(CACHE).then(cache => cache.addAll(SHELL)).then(() => self.skipWaiting())));
self.addEventListener('activate', event => event.waitUntil(caches.keys().then(keys => Promise.all(keys.filter(key => key.startsWith('homesentinel-') && key !== CACHE && key !== MODEL).map(key => caches.delete(key)))).then(() => self.clients.claim())));
self.addEventListener('fetch', event => {
  const request = event.request;
  const url = new URL(request.url);
  if (request.method !== 'GET' || url.origin !== self.location.origin || url.pathname.startsWith('/api/')) return;
  if (PERSON.test(url.pathname) && !url.search && !request.headers?.has('range')) {
    event.respondWith(modelAsset(request));
  } else if (request.mode === 'navigate') {
    event.respondWith(fetch(request).catch(() => caches.match(['/camera.html','/sense.html'].includes(url.pathname)?url.pathname:'/')));
  } else if (SHELL.includes(url.pathname + url.search)) {
    event.respondWith(fetch(request).catch(() => caches.match(url.pathname + url.search)));
  }
});

self.addEventListener('push', event => {
  let data;
  try { data=event.data?.json(); } catch { return; }
  const title=({
    '-1':'Thông báo thử thành công',
    1:'Có hoạt động cần kiểm tra',
    2:'Ưu tiên kiểm tra khu vực',
    3:'Cần kiểm tra ngay',
    4:'Thiết bị ngừng báo trạng thái'
  })[data?.level];
  if(!Number.isInteger(data?.level)||!title)return;
  event.waitUntil(self.registration.showNotification('HomeSentinel · '+title,{
    body:data.level===-1?'Máy này đã nhận thông báo thử.':'Mở HomeSentinel để xem chi tiết.',
    icon:'/icons/icon-192.png?v=2',tag:'hs-alert-'+data.id
  }));
});
self.addEventListener('notificationclick',event=>{
  event.notification.close();
  event.waitUntil((async()=>{
    const windows=await self.clients.matchAll({type:'window',includeUncontrolled:true});
    const dashboard=windows.find(c=>new URL(c.url).pathname==='/');
    // Navigating an active sensor or camera tab would disarm it.
    if(dashboard){
      await dashboard.focus();
      dashboard.postMessage({type:'open-alerts'});
      return;
    }
    await self.clients.openWindow('/#nhan');
  })());
});
