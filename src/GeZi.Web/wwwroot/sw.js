/* 鸽子下载 Service Worker（0.0.11）
   只缓存静态资源，绝不缓存 API：任务/账号/设置等接口一律直连网络。
   所有路径相对 SW 自身作用域（网关前缀 /app/gezi-downloader/ 或独立端口 /），
   不写死前缀，两种入口都正确。 */
const CACHE = 'gezi-static-v0.0.11';
const STATIC_ASSETS = [
  './',
  'index.html',
  'style.css',
  'app.js',
  'logo.png',
  'manifest.webmanifest',
  'vendor/qrcode.js',
];

self.addEventListener('install', (e) => {
  e.waitUntil((async () => {
    const cache = await caches.open(CACHE);
    // 逐个缓存、单个失败不拖垮整体（网关下个别资源 404 时仍能装上）
    await Promise.allSettled(STATIC_ASSETS.map((u) => cache.add(u)));
    await self.skipWaiting();
  })());
});

self.addEventListener('activate', (e) => {
  e.waitUntil((async () => {
    const keys = await caches.keys();
    await Promise.all(keys.filter((k) => k !== CACHE).map((k) => caches.delete(k)));
    await self.clients.claim();
  })());
});

self.addEventListener('fetch', (e) => {
  const req = e.request;
  if (req.method !== 'GET') return; // 写操作直连
  let url;
  try { url = new URL(req.url); } catch { return; }
  if (url.origin !== self.location.origin) return; // 跨域直连
  // API 永不缓存：网关前缀下是 /app/gezi-downloader/api/...，独立端口是 /api/...
  if (url.pathname.includes('/api/') || url.pathname.endsWith('/api')) return;

  // 页面导航：网络优先（拿最新 index），断网回退缓存首页
  if (req.mode === 'navigate') {
    e.respondWith((async () => {
      try {
        const res = await fetch(req);
        const cache = await caches.open(CACHE);
        cache.put('index.html', res.clone()).catch(() => {});
        return res;
      } catch {
        const cache = await caches.open(CACHE);
        return (await cache.match('index.html')) || (await cache.match('./'))
          || new Response('离线且无缓存', { status: 503 });
      }
    })());
    return;
  }

  // 静态资源：缓存优先 + 后台更新（stale-while-revalidate）
  e.respondWith((async () => {
    const cache = await caches.open(CACHE);
    const hit = await cache.match(req, { ignoreSearch: true });
    const network = fetch(req).then((res) => {
      if (res && res.ok) cache.put(req, res.clone()).catch(() => {});
      return res;
    }).catch(() => null);
    if (hit) {
      e.waitUntil(network.catch(() => {}));
      return hit;
    }
    const res = await network;
    return res || new Response('离线且无缓存', { status: 503 });
  })());
});
