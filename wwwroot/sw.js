const CACHE = 'homesentinel-shell-v38';
const SHELL = ['/', '/style.css?v=26', '/app.js?v=26', '/guard.js?v=9', '/icons/icon-192.png?v=2', '/icons/icon-512.png?v=2', '/manifest.webmanifest', '/vendor/qrcode.js', '/native-guard.js?v=1'];
self.addEventListener('install', event => event.waitUntil(caches.open(CACHE).then(cache => cache.addAll(SHELL)).then(() => self.skipWaiting())));
self.addEventListener('activate', event => event.waitUntil(caches.keys().then(keys => Promise.all(keys.filter(key => key.startsWith('homesentinel-') && key !== CACHE).map(key => caches.delete(key)))).then(() => self.clients.claim())));
self.addEventListener('fetch', event => {
  const request = event.request;
  const url = new URL(request.url);
  if (request.method !== 'GET' || url.origin !== self.location.origin || url.pathname.startsWith('/api/')) return;
  if (request.mode === 'navigate') {
    event.respondWith(fetch(request).catch(() => caches.match('/')));
  } else if (SHELL.includes(url.pathname + url.search)) {
    event.respondWith(fetch(request).catch(() => caches.match(url.pathname + url.search)));
  }
});
