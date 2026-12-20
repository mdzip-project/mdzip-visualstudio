// Runs the compare page (compare.html) in headless Chromium with a fake
// Visual Studio host: shows a comparison and a merge, resolves the merge, and
// checks what reaches "disk". Needs a repository where a merge left an .mdz
// conflicted.
// Usage: node test/compare.mjs <conflicted.mdz> [screenshot folder]
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.PLAYWRIGHT_PATH ?? 'playwright');
const file = path.resolve(process.argv[2]);
const shots = process.argv[3];
const webDir = path.resolve(import.meta.dirname, '../../src/MDZip.VisualStudio/WebView');
const blob = (stage) => execFileSync('git', ['cat-file', 'blob', `:${stage}:./${path.basename(file)}`], { cwd: path.dirname(file), maxBuffer: 1 << 30 });
const versions = { result: fs.readFileSync(file), base: blob(1), ours: blob(2), theirs: blob(3) };

const shim = `<script>
window.__log = []; window.__listeners = []; window.__saves = 0; window.__holdSaves = false;
window.chrome = { webview: {
  postMessage(m) {
    window.__log.push(m);
    if (m.type === 'written') { window.__saves++; if (!window.__holdSaves) setTimeout(() => window.__send({ type: 'saved' }), 20); }
  },
  addEventListener(t, l) { window.__listeners.push(l); },
} };
window.__send = (data, objects) => window.__listeners.forEach(l => l({ data, additionalObjects: objects || [] }));
</script>`;
const server = http.createServer((req, res) => {
  const name = new URL(req.url, 'http://x').pathname.slice(1);
  if (name.startsWith('v/')) { const b = versions[name.slice(2)]; res.writeHead(b ? 200 : 404).end(b); return; }
  const full = path.join(webDir, name);
  if (!full.startsWith(webDir) || !fs.existsSync(full)) { res.writeHead(404).end(); return; }
  let body = fs.readFileSync(full);
  if (name.endsWith('.html')) body = Buffer.from(body.toString().replace(/<meta http-equiv="Content-Security-Policy"[\s\S]*?>/, '').replace('<body>', '<body>' + shim));
  res.writeHead(200, { 'Content-Type': name.endsWith('.js') ? 'text/javascript' : 'text/html' }).end(body);
});
await new Promise((r) => server.listen(0, r));
const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1400, height: 900 } });
page.on('console', (m) => { if (m.type() === 'error') console.log('  console error:', m.text().slice(0, 200)); });
await page.goto(`http://localhost:${server.address().port}/compare.html`);

let failures = 0;
const check = (ok, what) => { console.log((ok ? '  ok   ' : '  FAIL ') + what); if (!ok) failures++; };
const last = (type) => page.evaluate((t) => window.__log.filter((m) => m.type === t).pop(), type);
const count = (type) => page.evaluate((t) => window.__log.filter((m) => m.type === t).length, type);
const wait = (type, n) => page.waitForFunction(([t, n]) => window.__log.filter((m) => m.type === t).length >= n, [type, n], { timeout: 60000 });
const shot = async (name) => { if (shots) await page.screenshot({ path: path.join(shots, name + '.png') }); };
const look = { colorScheme: 'dark', colors: { 'background-color': '#1f1f1f', 'foreground-color': '#dcdcdc', 'border-color': '#3d3d3d', 'muted-foreground-color': '#9a9a9a', 'hover-background-color': '#333333', 'accent-color': '#7160e8', 'link-color': '#7fb6ff' } };
const merge = (extra = {}) => page.evaluate(async (message) => {
  const dir = await navigator.storage.getDirectory();
  window.__handle = await dir.getFileHandle('scratch' + Math.random() + '.mdz', { create: true });
  window.__send(message, [window.__handle]);
}, { type: 'merge', fileName: path.basename(file), url: '/v/result', versions: { base: '/v/base', ours: '/v/ours', theirs: '/v/theirs' }, oursLabel: 'main', theirsLabel: 'other', ...look, ...extra });
const scratchText = () => page.evaluate(async () => Array.from(new Uint8Array(await (await window.__handle.getFile()).arrayBuffer())));

check((await count('ready')) === 1, 'the page says it is ready');
await page.evaluate((m) => window.__send(m), { type: 'diff', before: { label: 'Current', fileName: 'a.mdz', url: '/v/ours' }, after: { label: 'Incoming', fileName: 'a.mdz', url: '/v/theirs' }, ...look });
await wait('loaded', 1);
await page.waitForTimeout(500);
check(/Current/.test(await page.innerText('#root')) && /Incoming/.test(await page.innerText('#root')), 'a comparison shows both sides');
await shot('diff-source');
await page.evaluate((m) => window.__send(m), { type: 'diff', before: { label: 'Last commit', fileName: 'a.mdz', missingMessage: 'Not in the last commit.' }, after: { label: 'File', fileName: 'a.mdz', url: '/v/theirs' }, rendered: true, ...look });
await wait('loaded', 2);
await page.waitForTimeout(500);
check((await count('error')) === 0, 'a comparison with no committed version works');
await shot('diff-new-rendered');

await merge();
await wait('loaded', 3);
await page.waitForTimeout(500);
const conflicts = (await last('loaded')).conflicts;
check(conflicts > 0, `the merge shows ${conflicts} conflicts`);
await shot('merge');

// Several quick changes while a save is held: they're saved one at a time, ending with the newest.
await page.evaluate(() => { window.__holdSaves = true; });
for (let i = 0; i < 2; i++) { await page.locator('button:visible', { hasText: /^Accept Incoming$/ }).first().click(); await page.waitForTimeout(700); }
check((await page.evaluate(() => window.__saves)) === 1, 'a second save waits for the first');
await page.evaluate(() => { window.__holdSaves = false; window.__send({ type: 'saved' }); });
await page.waitForFunction(() => window.__saves === 2, null, { timeout: 10000 });
check(true, 'then the newest change is saved');

check((await last('busy')).busy === true, 'the page is busy while changes are unsaved');
await page.waitForFunction(() => window.__log.filter((m) => m.type === 'busy').pop().busy === false, null, { timeout: 10000 });
check(true, 'and says when all is saved');

await page.locator('button:visible', { hasText: /Complete Merge/ }).first().click();
await wait('complete', 1);
const remaining = (await last('complete')).remaining;
check(remaining === conflicts - 2, `Complete Merge reports ${remaining} left`);
const bytes = Buffer.from(await scratchText());
versions.result = bytes;
check(bytes.length > 100 && bytes[0] === 0x50 && bytes[1] === 0x4b, 'the scratch file is an archive');

await merge({ keepMode: true });
await wait('loaded', 4);
check((await last('loaded')).conflicts === conflicts - 2, 'the saved archive opens with the conflicts that were left');

await page.evaluate(() => window.__send({ type: 'notice', text: 'Both branches changed it.', actions: [{ id: 'ours', label: 'Keep Current' }, { id: 'theirs', label: 'Take Incoming' }] }));
await page.click('#notice button:has-text("Take Incoming")');
check((await last('action')).id === 'theirs', 'the bar reports the choice');
await shot('notice');
await page.evaluate(() => window.__send({ type: 'notice' }));
check(await page.isHidden('#notice'), 'the bar goes away');
await page.evaluate((l) => window.__send({ type: 'theme', ...l, colorScheme: 'light', colors: { 'background-color': '#ffffff', 'foreground-color': '#1e1e1e', 'border-color': '#d0d0d0', 'muted-foreground-color': '#616161', 'hover-background-color': '#e6e6e6', 'accent-color': '#0e70c0', 'link-color': '#0e70c0' } }), look);
// The page, and every heading, button and label in the merge: text must stand out from what's behind it.
const unreadable = () => page.waitForTimeout(500).then(() => page.evaluate(() => { // after the color transitions
  const rgb = (c) => (c.match(/[\d.]+/g) ?? []).map(Number);
  const light = ([r, g, b]) => { const f = (v) => ((v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4); return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
  const behind = (el) => { for (; el; el = el.parentElement) { const c = rgb(getComputedStyle(el).backgroundColor); if (c.length === 3 || c[3] > 0.9) return c; } return [255, 255, 255]; };
  return [...document.querySelectorAll('#root *')].filter((el) => {
    if (!el.checkVisibility() || el.closest(':disabled') || !([...el.childNodes].some((n) => n.nodeType === 3 && n.data.trim()) || el.tagName === 'svg')) return false;
    const a = light(rgb(getComputedStyle(el).color)), b = light(behind(el));
    return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05) < 2.5;
  }).map((el) => (el.className.baseVal ?? el.className) + ': ' + el.textContent.slice(0, 30));
}));
const lightBad = await unreadable();
check((await page.evaluate(() => getComputedStyle(document.body).backgroundColor)) === 'rgb(255, 255, 255)' && !lightBad.length, 'changing to light recolors the merge, all of it readable' + (lightBad.length ? ': ' + lightBad.slice(0, 6).join(' | ') : ''));
await shot('merge-light');
await page.evaluate((l) => window.__send({ type: 'theme', ...l }), look);
const darkBad = await unreadable();
check(!darkBad.length, 'and back to dark' + (darkBad.length ? ': ' + darkBad.slice(0, 6).join(' | ') : ''));
check((await count('error')) === 0, 'no errors' + ((await count('error')) ? ': ' + (await last('error')).message : ''));
console.log(failures ? `${failures} FAILED` : 'all passed');
await browser.close();
server.close();
process.exit(failures ? 1 : 0);
