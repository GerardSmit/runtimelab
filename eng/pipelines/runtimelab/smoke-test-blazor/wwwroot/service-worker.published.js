// The published version of the service worker of the PWA template: it uses the assets manifest.
self.importScripts('./service-worker-assets.js');
self.addEventListener('install', event => event.waitUntil(self.skipWaiting()));
self.addEventListener('fetch', () => { });
