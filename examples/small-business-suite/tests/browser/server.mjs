import http from 'node:http';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { STAFF_DOMAIN } from '../../tools/setup-business.mjs';

export const WEB = fileURLToPath(new URL('../../web/', import.meta.url));
const TYPES = {
  html: 'text/html; charset=utf-8', mjs: 'text/javascript', js: 'text/javascript', css: 'text/css', json: 'application/json',
  svg: 'image/svg+xml', png: 'image/png', webmanifest: 'application/manifest+json',
};

/** Serves the client. `extra` holds answers by path that stand in for a file; `roots` are searched in order. */
export async function serve({ roots = [WEB], extra = {} } = {}) {
  const find = async (name) => {
    if (extra[name] !== undefined) return extra[name];
    for (const root of roots) {
      try { return await readFile(path.join(root, path.normalize(name))); } catch { /* look in the next one */ }
    }
    return null;
  };
  const server = http.createServer(async (request, response) => {
    const asked = decodeURIComponent(new URL(request.url, 'http://local').pathname);
    const name = asked.endsWith('/') ? `${asked}index.html` : asked;
    const body = await find(name);
    // A sandboxed frame has no origin of its own, so its module requests need this header.
    const headers = { 'access-control-allow-origin': '*', 'cache-control': 'no-store', 'content-type': TYPES[name.split('.').pop()] ?? 'text/plain' };
    response.writeHead(body === null ? 404 : 200, headers);
    response.end(body ?? '');
  });
  await new Promise((done) => server.listen(0, '127.0.0.1', done));
  return { url: `http://127.0.0.1:${server.address().port}`, close: () => new Promise((done) => { server.closeAllConnections(); server.close(done); }) };
}

/** The client and a running server at one address, as the deployment has them. */
export async function together(api) {
  const files = await serve({ extra: { '/config.json': JSON.stringify({ baseUrl: '/', staffDomain: STAFF_DOMAIN }) } });
  const front = http.createServer((request, response) => {
    const to = new URL(request.url, /^\/(api|health)/.test(request.url) ? api : files.url);
    const onward = http.request(to, { method: request.method, headers: { ...request.headers, host: to.host } }, (answer) => { response.writeHead(answer.statusCode, answer.headers); answer.pipe(response); });
    onward.on('error', () => response.destroy());
    request.pipe(onward);
  });
  await new Promise((done) => front.listen(0, '127.0.0.1', done));
  return { url: `http://127.0.0.1:${front.address().port}`, close: async () => { front.closeAllConnections(); front.close(); await files.close(); } };
}
