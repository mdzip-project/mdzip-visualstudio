// Runs the web view page in headless Chromium with a fake Visual Studio host
// and drives it the way the MDZip Contents and Search tool windows do: checks
// the 'contents' file list, then sends each 'act' (new document, rename, move
// a folder, entry point, add files, README/AGENTS, delete, extract, open at a
// line) and checks the list that comes back. The extract folder is in the
// page's private storage (OPFS) here; Visual Studio gives a real one.
// Usage: node test/contents.mjs <file.mdz>
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.PLAYWRIGHT_PATH ?? 'playwright');
const file = path.resolve(process.argv[2]);
const webDir = path.resolve(import.meta.dirname, '../../src/MDZip.VisualStudio/WebView');

const shim = `<script>
window.__log = [];
window.__listeners = [];
window.chrome = { webview: {
  postMessage(m) {
    window.__log.push(m);
    if (m.type === 'ready') navigator.storage.getDirectory().then(d => d.getFileHandle('scratch.mdz', { create: true })).then(h =>
      window.__listeners.forEach(l => l({ data: { type: 'open', fileName: ${JSON.stringify(path.basename(file))}, colorScheme: 'dark', navigation: false }, additionalObjects: [h] })));
  },
  addEventListener(t, l) { window.__listeners.push(l); },
} };
window.__send = (data, objects) => window.__listeners.forEach(l => l({ data, additionalObjects: objects || [] }));
</script>`;

const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://x');
  if (url.pathname === '/__add/pixel.png') { res.writeHead(200, { 'Content-Type': 'image/png' }).end(Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64')); return; }
  if (url.pathname === '/__mdzfile/file') { res.writeHead(200, { 'Content-Type': 'application/octet-stream' }); fs.createReadStream(file).pipe(res); return; }
  const name = url.pathname === '/' ? 'index.html' : url.pathname.slice(1);
  const full = path.join(webDir, name);
  if (!full.startsWith(webDir) || !fs.existsSync(full)) { res.writeHead(404).end(); return; }
  let body = fs.readFileSync(full);
  if (name === 'index.html') body = Buffer.from(body.toString().replace(/<meta http-equiv="Content-Security-Policy"[\s\S]*?>/, '').replace('<body>', '<body>' + shim));
  const type = name.endsWith('.js') ? 'text/javascript' : name.endsWith('.html') ? 'text/html' : 'application/octet-stream';
  res.writeHead(200, { 'Content-Type': type }).end(body);
});
await new Promise(r => server.listen(0, r));

const browser = await chromium.launch();
const page = await browser.newPage();
page.on('console', m => { if (m.type() === 'error') console.log('  console error:', m.text().slice(0, 200)); });
await page.goto(`http://localhost:${server.address().port}/`);

let failures = 0;
const check = (ok, what) => { console.log((ok ? '  ok   ' : '  FAIL ') + what); if (!ok) failures++; };
const log = () => page.evaluate(() => window.__log);
const lastContents = async () => (await log()).filter(m => m.type === 'contents').pop();
const paths = async () => ((await lastContents())?.files ?? []).map(f => f.path);
let actId = 0;
// Sends an action and waits for 'acted' and the list to settle.
async function act(action, objectsScript) {
  const id = ++actId;
  const errorsBefore = (await log()).filter(m => m.type === 'error').length;
  await page.evaluate(async ({ action, id, objectsScript }) => {
    const objects = objectsScript ? await (0, eval)(objectsScript)() : [];
    window.__send({ type: 'act', id, ...action }, objects);
  }, { action, id, objectsScript });
  await page.waitForFunction((id) => window.__log.some(m => m.type === 'acted' && m.id === id), id, { timeout: 30000 });
  await page.waitForTimeout(400);
  const errors = (await log()).filter(m => m.type === 'error').slice(errorsBefore);
  return errors.length ? errors[errors.length - 1].message : null;
}

await page.waitForFunction(() => window.__log.some(m => m.type === 'contents'), null, { timeout: 60000 });
const first = await lastContents();
console.log(`opened ${path.basename(file)}: ${first.files.length} files, entry point ${first.entryPoint}, showing ${first.currentPath}`);
check(first.files.length > 0 && first.entryPoint, 'contents lists files and the entry point');
const navVisible = () => page.evaluate(() => !!document.querySelector('.navigation-pane-visible'));
check(!(await navVisible()), 'the editor\'s own contents pane is hidden');

let err = await act({ action: 'newDocument', dir: 'notes', name: 'first' });
check(!err && (await paths()).includes('notes/first.md'), 'new document notes/first.md' + (err ? ': ' + err : ''));
check((await lastContents()).currentPath === 'notes/first.md', 'the new document is shown');

err = await act({ action: 'newDocument', dir: 'notes', name: 'first.md' });
check(err && /already exists/.test(err), 'a second notes/first.md is refused');

err = await act({ action: 'rename', path: 'notes/first.md', to: 'notes/renamed.md' });
check(!err && (await paths()).includes('notes/renamed.md') && !(await paths()).includes('notes/first.md'), 'rename a file' + (err ? ': ' + err : ''));

err = await act({ action: 'rename', path: 'notes', to: 'moved/notes' });
check(!err && (await paths()).includes('moved/notes/renamed.md'), 'move a folder' + (err ? ': ' + err : ''));

err = await act({ action: 'setEntryPoint', path: 'moved/notes/renamed.md' });
check(!err && (await lastContents()).entryPoint === 'moved/notes/renamed.md', 'make entry point' + (err ? ': ' + err : ''));
err = await act({ action: 'setEntryPoint', path: first.entryPoint });
check(!err && (await lastContents()).entryPoint === first.entryPoint, 'entry point back');

err = await act({ action: 'addFiles', dir: 'media', files: [{ name: 'pixel.png', url: '/__add/pixel.png' }] });
const png = ((await lastContents()).files.find(f => f.path === 'media/pixel.png'));
check(!err && png?.kind === 'image', 'add a file Visual Studio serves (an image)' + (err ? ': ' + err : ''));

for (const kind of ['README', 'AGENTS']) {
  err = await act({ action: 'addSupportFile', kind });
  check(!err && (await paths()).includes(kind + '.md'), `add ${kind}.md` + (err ? ': ' + err : ''));
}

err = await act({ action: 'extract', folders: ['moved'] }, `async () => {
  const d = await navigator.storage.getDirectory();
  return [await d.getDirectoryHandle('out', { create: true })];
}`);
const extracted = await page.evaluate(async () => {
  const out = await (await navigator.storage.getDirectory()).getDirectoryHandle('out');
  const notes = await out.getDirectoryHandle('moved').then(m => m.getDirectoryHandle('notes')).catch(() => null);
  const file = await notes?.getFileHandle('renamed.md').then(h => h.getFile()).catch(() => null);
  return file ? await file.text() : null;
});
const extractNote = (await log()).filter(m => m.type === 'acted' && m.message).pop()?.message;
check(!err && extracted?.startsWith('# first'), `extract a folder (keeps the folder): ${extractNote ?? err}`);

err = await act({ action: 'delete', folders: ['moved'], paths: ['media/pixel.png'] });
check(!err && !(await paths()).some(p => p.startsWith('moved/') || p === 'media/pixel.png'), 'delete a folder and a file' + (err ? ': ' + err : ''));

const docs = (await lastContents()).files.filter(f => f.kind === 'document');
const target = docs.find(f => f.path !== first.entryPoint && f.path !== 'README.md' && f.path !== 'AGENTS.md') ?? docs[0];
err = await act({ action: 'open', path: target.path, line: 40 });
check(!err && (await lastContents()).currentPath === target.path, `open ${target.path} at line 40` + (err ? ': ' + err : ''));

const dirty = (await log()).filter(m => m.type === 'dirty').pop();
check(dirty?.dirty === true, 'the edits mark the file dirty (saved the usual way)');

await page.evaluate(() => window.__send({ type: 'navigation', visible: true }));
await page.waitForTimeout(300);
check(await navVisible(), 'Show Contents Pane in the Editor shows it again');
console.log(failures ? `${failures} FAILED` : 'all passed');
await browser.close();
server.close();
process.exit(failures ? 1 : 0);
