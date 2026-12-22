// Runs the web view page in headless Chromium with a fake Visual Studio and
// checks Download Web Images (web-images.ts): the offer, Not now, Cancel, the
// download with and without noting sources, the result list and Undo, and the
// offer after adding a Markdown file that uses web images. Visual Studio's
// side of the download (WebImageFetch.cs) is test/WebImageHarness; here the
// fake host answers each 'fetchImage' itself.
// Usage: node test/web-images.mjs   (PLAYWRIGHT_PATH as for test/contents.mjs)
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';
import { MdzArchiveCore } from '@mdzip/core-js';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.PLAYWRIGHT_PATH ?? 'playwright');
const fixtures = path.resolve(import.meta.dirname, 'fixtures');
const file = path.join(fixtures, 'web-images.mdz');
const webDir = path.resolve(import.meta.dirname, '../../src/MDZip.VisualStudio/WebView');
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');

// The fake Visual Studio: opens the file with a scratch file in the page's
// private storage, and answers 'fetchImage' the way MdzEditorPane.cs does.
const shim = `<script>
window.__log = [];
window.__listeners = [];
window.__holdSlow = false;
window.__send = (data, objects) => window.__listeners.forEach(l => l({ data, additionalObjects: objects || [] }));
window.chrome = { webview: {
  postMessage(m) {
    window.__log.push(m);
    if (m.type === 'ready') navigator.storage.getDirectory().then(d => d.getFileHandle('scratch.mdz', { create: true })).then(h =>
      window.__send({ type: 'open', fileName: 'web-images.mdz', colorScheme: 'dark', navigation: false }, [h]));
    if (m.type === 'fetchImage') {
      const answer = (a) => setTimeout(() => window.__send({ type: 'fetchedImage', id: m.id, ...a }), 30);
      if (m.url.includes('missing')) answer({ ok: false, reason: 'not-found', status: 404 });
      else if (m.url.includes('slow')) { if (!window.__holdSlow) answer({ ok: false, reason: 'timeout' }); }
      else answer({ ok: true, url: location.origin + '/__img/pixel.png?' + m.id });
    }
  },
  addEventListener(t, l) { window.__listeners.push(l); },
} };
</script>`;

const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://x');
  if (url.pathname === '/__img/pixel.png') { res.writeHead(200, { 'Content-Type': 'application/octet-stream' }).end(PNG); return; }
  if (url.pathname.startsWith('/__add/')) {
    const name = path.basename(url.pathname);
    const body = name === 'pixel.png' ? PNG : fs.readFileSync(path.join(fixtures, name));
    res.writeHead(200, { 'Content-Type': 'application/octet-stream' }).end(body);
    return;
  }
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
const origin = `http://localhost:${server.address().port}`;

const browser = await chromium.launch();
const page = await browser.newPage();
// The preview tries to show the web images before they're downloaded; those
// addresses don't exist (in Visual Studio the page's CSP blocks them).
page.on('console', m => { if (m.type() === 'error' && !m.text().includes('ERR_NAME_NOT_RESOLVED')) console.log('  console error:', m.text().slice(0, 200)); });
page.on('pageerror', e => console.log('  page error:', e.message));
await page.goto(origin + '/');

let failures = 0;
const check = (ok, what) => { console.log((ok ? '  ok   ' : '  FAIL ') + what); if (!ok) failures++; };
const log = () => page.evaluate(() => window.__log);
const mark = async () => (await log()).length;
const since = async (start, type) => (await log()).slice(start).filter(m => !type || m.type === type);
const lastContents = async () => (await log()).filter(m => m.type === 'contents').pop();
const paths = async () => ((await lastContents())?.files ?? []).map(f => f.path);
const lastDirty = async () => (await log()).filter(m => m.type === 'dirty').pop()?.dirty;
const dialogText = () => page.locator('.mdz-wi-dialog').innerText();
const line = (text, part) => text.split('\n').find(l => l.includes(part)) ?? '';
const click = (label) => page.locator('.mdz-wi-dialog button', { hasText: label }).click();
const waitForDialog = (title) => page.locator('.mdz-wi-dialog h2', { hasText: title }).waitFor({ timeout: 20000 });
const noDialog = () => page.locator('.mdz-wi-dialog').waitFor({ state: 'detached', timeout: 20000 });
// The scratch file Visual Studio would save, read back as an archive.
async function scratch() {
  const bytes = await page.evaluate(async () => {
    const dir = await navigator.storage.getDirectory();
    const f = await (await dir.getFileHandle('scratch.mdz')).getFile();
    return [...new Uint8Array(await f.arrayBuffer())];
  });
  return bytes.length ? MdzArchiveCore.open(new Uint8Array(bytes)) : null;
}
async function waitWritten(start) {
  await page.waitForFunction((start) => window.__log.slice(start).some(m => m.type === 'written' && m.current), start, { timeout: 20000 });
}

await page.waitForFunction(() => window.__log.some(m => m.type === 'contents'), null, { timeout: 60000 });
check((await paths()).includes('index.md'), 'opened web-images.mdz');

// ---- Not now ----
let start = await mark();
await page.evaluate(() => window.__send({ type: 'webImages' }));
await waitForDialog('Images from the web');
let text = await dialogText();
check(text.includes('This document uses 5 images from the web'), 'the offer counts 5 images (badge left out): ' + text.split('\n').find(l => l.includes('uses')));
check(text.includes('1 status badge stays a link'), 'it says the badge stays a link');
check(text.includes("Only copy images you're allowed to share"), 'it says downloading contacts the websites');
check(await page.locator('.mdz-wi-dialog input.mdz-wi-record').isChecked(), 'Note where each one came from is ticked by default');
await click('Not now');
await noDialog();
check((await since(start, 'fetchImage')).length === 0, 'Not now downloads nothing');

// ---- Escape is Not now ----
await page.evaluate(() => window.__send({ type: 'webImages' }));
await waitForDialog('Images from the web');
await page.keyboard.press('Escape');
await noDialog();
check((await since(start, 'fetchImage')).length === 0, 'Escape downloads nothing');

// ---- Cancel ----
start = await mark();
await page.evaluate(() => { window.__holdSlow = true; window.__send({ type: 'webImages' }); });
await waitForDialog('Images from the web');
await click('Download');
await waitForDialog('Downloading images');
await page.waitForFunction(() => window.__log.some(m => m.type === 'fetchImage' && m.url.includes('slow')), null, { timeout: 20000 });
await page.waitForTimeout(300);
check(/Downloading \d of 4/.test(await dialogText()), 'progress: ' + line(await dialogText(), ' of '));
await click('Cancel');
await noDialog();
await page.waitForTimeout(300);
check((await since(start, 'cancelImages')).length === 1, 'Cancel tells Visual Studio to stop');
check(!(await paths()).some(p => p.startsWith('images/')), 'Cancel changes nothing');
check((await since(start, 'dirty')).every(m => !m.dirty), 'Cancel leaves the file unchanged');
await page.evaluate(() => { window.__holdSlow = false; });

// ---- Download, noting sources ----
start = await mark();
await page.evaluate(() => window.__send({ type: 'webImages' }));
await waitForDialog('Images from the web');
await click('Download');
await waitForDialog('Images from the web');
await page.locator('.mdz-wi-summary').waitFor({ timeout: 20000 });
text = await dialogText();
const fetched = (await since(start, 'fetchImage')).map(m => m.url);
check(fetched.length === 4 && !fetched.some(u => u.startsWith('http:') || u.includes('shields.io')), `asked Visual Studio for 4 images, not the http one or the badge (${fetched.length})`);
check(new Set(fetched).size === fetched.length, 'each address is downloaded once, though the photo is used twice');
check(text.includes("Added 2 images to the file. 3 couldn't be added and still load from the web:"), 'summary: ' + line(text, 'Added'));
check(text.includes('images.example.org/missing.png — not found (404)'), 'lists the missing image: not found (404)');
check(text.includes('slow.example.org/slow.png — took too long'), 'lists the slow image: took too long');
check(text.includes("example.org/old.png — not a secure (https) address, so it wasn't downloaded"), 'lists the http image');
check(text.includes("The document isn't saved yet."), "says it isn't saved yet");
await page.waitForTimeout(500);
check((await paths()).includes('images/photo.png') && (await paths()).includes('images/logo.png'), 'images/photo.png and images/logo.png are in the file');
check(await lastDirty() === true, 'the file is marked unsaved');
await waitWritten(start);
let archive = await scratch();
let index = await archive.readText('index.md');
let second = await archive.readText('docs/second.md');
check(index.includes('![A photo](images/photo.png "From the web")') && index.includes('![Again](images/photo.png)'), 'both uses of the photo point at images/photo.png, title kept');
check(index.includes('<img src="images/logo.png" alt="Logo" width="120" align="right">'), 'the HTML image keeps its width and align');
check(second.includes('![The logo again](../images/logo.png)'), 'docs/second.md points at ../images/logo.png');
check(index.includes('https://images.example.org/missing.png') && index.includes('https://img.shields.io/badge/') && index.includes('`![code](https://example.org/code.png)`'), 'failures, the badge and code keep their links');
let manifest = await archive.readManifest();
check(manifest?.assetSources?.['images/photo.png']?.url === 'https://images.example.org/photo.png', 'the manifest notes where images/photo.png came from');

// ---- Undo ----
start = await mark();
await click('Undo');
await noDialog();
await page.waitForTimeout(500);
check(!(await paths()).some(p => p.startsWith('images/')), 'Undo takes the images out again');
check(await lastDirty() === false, 'Undo leaves the file as it was: no unsaved changes');
await waitWritten(start);
archive = await scratch();
check((await archive.readText('index.md')).includes('https://images.example.org/photo.png'), 'the scratch file has the links back');

// ---- Download without noting sources, then save ----
start = await mark();
await page.evaluate(() => window.__send({ type: 'webImages' }));
await waitForDialog('Images from the web');
await page.locator('.mdz-wi-dialog input.mdz-wi-record').uncheck();
await click('Download');
await page.locator('.mdz-wi-summary').waitFor({ timeout: 20000 });
await click('OK');
await noDialog();
await waitWritten(start);
archive = await scratch();
manifest = await archive.readManifest();
check(archive.listPaths().includes('images/photo.png') && !manifest?.assetSources, 'unticked: the images are added, no sources noted');
await page.evaluate(() => window.__send({ type: 'persisted' }));

// ---- Adding a Markdown file that uses web images ----
start = await mark();
await page.evaluate((origin) => window.__send({ type: 'act', id: 91, action: 'addFiles', dir: 'notes', files: [{ name: 'pixel.png', url: origin + '/__add/pixel.png' }] }), origin);
await page.waitForFunction(() => window.__log.some(m => m.type === 'acted' && m.id === 91), null, { timeout: 20000 });
await page.waitForTimeout(500);
check(await page.locator('.mdz-wi-dialog').count() === 0, 'adding an image file offers nothing');
await page.evaluate((origin) => window.__send({ type: 'act', id: 92, action: 'addFiles', dir: 'notes', files: [{ name: 'added-with-web-images.md', url: origin + '/__add/added-with-web-images.md' }] }), origin);
await waitForDialog('Images from the web');
text = await dialogText();
await page.waitForTimeout(300);
check((await paths()).includes('notes/added-with-web-images.md'), 'the Markdown file was added');
check(text.includes('This document uses 4 images from the web'), 'adding a Markdown file with web images offers to download (' + text.split('\n').find(l => l.includes('uses')) + ')');
const busy = await page.evaluate(() => { window.__send({ type: 'act', id: 93, action: 'setEntryPoint', path: 'index.md' }); return new Promise(r => setTimeout(() => r(window.__log.filter(m => m.type === 'error').pop()?.message), 300)); });
check(busy === 'Wait for Download Web Images to finish.', 'MDZip Contents waits while the dialog is open');
await click('Download');
await page.locator('.mdz-wi-summary').waitFor({ timeout: 20000 });
check(await lastDirty() === true, 'the download marks the file unsaved again');
await click('OK');
await noDialog();
archive = await scratch();
check((await archive.readText('notes/added-with-web-images.md')).includes('![From the web](../images/added.png)'), 'the added document points at ../images/added.png');

// ---- Nothing to download ----
start = await mark();
const only = await page.evaluate(async () => {
  window.__send({ type: 'act', id: 94, action: 'setEntryPoint', path: 'notes/added-with-web-images.md' });
  await new Promise(r => setTimeout(r, 800));
  window.__send({ type: 'act', id: 95, action: 'delete', paths: ['index.md', 'docs/second.md'] });
  await new Promise(r => setTimeout(r, 800));
  window.__send({ type: 'webImages' });
  await new Promise(r => setTimeout(r, 800));
  return window.__log.filter(m => m.type === 'notice').pop()?.message;
});
check(only === 'This document has no images from the web.', 'with none left, it says so: ' + only);
check(await page.locator('.mdz-wi-dialog').count() === 0, 'and shows no dialog');

await browser.close();
server.close();
console.log(failures ? `${failures} failed` : 'All passed.');
process.exit(failures ? 1 : 0);
