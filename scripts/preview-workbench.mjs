// Optional local viewer. Serves only the prototype and its existing brand SVGs.
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import path from 'node:path';

const root = path.resolve(import.meta.dirname, '..');
const files = new Map([
    ['/', 'docs/prototypes/chipdeck-workbench/index.html'],
    ...['index.html', 'workbench.css', 'workbench.mjs', 'model.mjs'].map(name => [`/docs/prototypes/chipdeck-workbench/${name}`, `docs/prototypes/chipdeck-workbench/${name}`]),
    ...['icon-light.svg', 'icon-dark.svg', 'icon-small.svg'].map(name => [`/docs/assets/chipdeck/${name}`, `docs/assets/chipdeck/${name}`]),
]);
const server = createServer(async (request, response) => {
    const pathname = new URL(request.url, 'http://127.0.0.1').pathname;
    if (pathname === '/') { response.writeHead(302, { Location: '/docs/prototypes/chipdeck-workbench/index.html' }); response.end(); return; }
    const relative = files.get(pathname);
    if (!relative || !['GET', 'HEAD'].includes(request.method)) { response.writeHead(404); response.end(); return; }
    try {
        const data = await readFile(path.join(root, relative));
        response.setHeader('Content-Type', ({ '.html': 'text/html; charset=utf-8', '.mjs': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.svg': 'image/svg+xml' })[path.extname(relative)]);
        response.setHeader('Cache-Control', 'no-store');
        response.end(request.method === 'HEAD' ? undefined : data);
    } catch { response.writeHead(500); response.end('Preview file unavailable'); }
});
server.on('error', error => { console.error(error.message); process.exitCode = 1; });
server.listen(4173, '127.0.0.1', () => console.log('ChipDeck design prototype: http://127.0.0.1:4173/docs/prototypes/chipdeck-workbench/index.html\nLocal fixture only; Ctrl+C stops this preview server.'));
