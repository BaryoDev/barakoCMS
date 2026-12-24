// Keeps one complete copy of the client for working without internet. A page is always served from a single finished copy, never half old
// and half new: a refresh builds the next copy on the side and it takes over when every file is in.
const PREFIX = 'suite-copy-';
const READY = './__ready';
const LINKS = [/\bfrom\s*["'](\.{1,2}\/[^"']+)["']/g, /\bimport\s*["'](\.{1,2}\/[^"']+)["']/g, /\bimport\(\s*["'](\.{1,2}\/[^"']+)["']\s*\)/g];
const HTML_LINKS = [/\b(?:src|href)="(\.\/[^"]+)"/g];

const here = (path) => new URL(path, self.registration.scope).href;

function linksIn(url, text) {
  const patterns = url.endsWith('.html') ? HTML_LINKS : /\.m?js$/.test(new URL(url).pathname) ? LINKS : [];
  return patterns.flatMap((p) => [...text.matchAll(p)].map((m) => new URL(m[1], url).href));
}

async function newestCopy() {
  const names = (await caches.keys()).filter((n) => n.startsWith(PREFIX)).sort().reverse();
  for (const name of names) {
    const copy = await caches.open(name);
    if (await copy.match(here(READY))) return { name, copy };
  }
  return null;
}

async function makeCopy(extra) {
  const name = `${PREFIX}${String(Date.now()).padStart(15, '0')}`;
  const copy = await caches.open(name);
  const seen = new Set();
  const visit = async (url) => {
    if (seen.has(url) || !url.startsWith(self.registration.scope)) return;
    seen.add(url);
    const answer = await fetch(url, { cache: 'no-cache' });
    // A part that is not installed answers 404. A lost connection throws and drops the whole new copy.
    if (!answer.ok) { if (answer.status >= 500) throw new Error(`${url} answered ${answer.status}`); return; }
    await copy.put(url, answer.clone());
    await Promise.all(linksIn(url, /\.(html|m?js)$/.test(new URL(url).pathname) ? await answer.text() : '').map(visit));
  };
  try {
    await Promise.all([here('./index.html'), here('./config.json'), ...extra].map(visit));
    await copy.put(here(READY), new Response('ready'));
  } catch (error) {
    await caches.delete(name);
    throw error;
  }
  for (const old of await caches.keys()) if (old.startsWith(PREFIX) && old < name) await caches.delete(old);
}

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', (event) => event.waitUntil(self.clients.claim()));

self.addEventListener('message', (event) => {
  if (event.data?.type !== 'refresh') return;
  event.waitUntil(makeCopy(event.data.urls ?? []).then(
    () => event.source?.postMessage({ type: 'kept' }),
    () => event.source?.postMessage({ type: 'not-kept' }),
  ));
});

self.addEventListener('fetch', (event) => {
  const { request } = event;
  const url = new URL(request.url);
  // The server's own answers are never kept, so its requests pass by untouched.
  if (request.method !== 'GET' || !url.href.startsWith(self.registration.scope) || /\/api\/|\/health$/.test(url.pathname)) return;
  url.hash = '';
  url.search = '';
  if (url.href === self.registration.scope) url.href = here('./index.html');
  event.respondWith((async () => (await (await newestCopy())?.copy.match(url.href)) ?? fetch(request))());
});
