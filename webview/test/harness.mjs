// Runs the web view page in headless Chromium with a fake Visual Studio host,
// opens an .mdz, types and presses Ctrl+S, and reports the browser's memory,
// stopping above a limit. The scratch file is in the page's private storage
// (OPFS) here; Visual Studio gives the page a handle to a real file instead.
// For the C# side too, see ../test/HostHarness.
// Usage: node test/harness.mjs <file.mdz> [limitMB=6000]
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.PLAYWRIGHT_PATH ?? 'playwright');
const file = path.resolve(process.argv[2]);
const limitMB = Number(process.argv[3] ?? 6000);
const webDir = path.resolve(import.meta.dirname, '../../src/MDZip.VisualStudio/WebView');

const shim = `<script>
window.__log = [];
const listeners = [];
window.chrome = { webview: {
  postMessage(m) {
    window.__log.push(m);
    if (m.type === 'ready') navigator.storage.getDirectory().then(d => d.getFileHandle('scratch.mdz', { create: true })).then(h =>
      listeners.forEach(l => l({ data: { type: 'open', fileName: ${JSON.stringify(path.basename(file))}, colorScheme: 'dark' }, additionalObjects: [h] })));
  },
  addEventListener(t, l) { listeners.push(l); },
} };
</script>`;

const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://x');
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
const url = `http://localhost:${server.address().port}/`;

const browser = await chromium.launch();
// Sum the memory of all Playwright browser processes (Windows).
function treeMB() {
  try {
    const out = execFileSync('powershell', ['-NoProfile', '-Command',
      `[math]::Round(((Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like '*ms-playwright*' } | Measure-Object WorkingSetSize -Sum).Sum)/1MB)`], { encoding: 'utf8' });
    return Number(out.trim());
  } catch { return -1; }
}
const page = await browser.newPage();
page.on('console', m => { if (m.type() === 'error') console.log('  console error:', m.text().slice(0, 200)); });
page.on('crash', () => console.log('  PAGE CRASHED'));
const t0 = Date.now();
await page.goto(url);
let peak = 0, opened = false;
for (let i = 0; i < 120 && !opened; i++) {
  await new Promise(r => setTimeout(r, 1000));
  const mb = treeMB(); peak = Math.max(peak, mb);
  const log = await page.evaluate(() => window.__log).catch(() => []);
  opened = log.some(m => m.type === 'opened');
  const err = log.find(m => m.type === 'error');
  console.log(`  ${((Date.now() - t0) / 1000).toFixed(0)}s  ${mb} MB${opened ? '  opened' : ''}${err ? '  error: ' + err.message : ''}`);
  if (mb > limitMB) { console.log('  OVER LIMIT, killing'); break; }
  if (err) break;
}
async function watch(label, secs) {
  for (let i = 0; i < secs; i++) {
    await new Promise(r => setTimeout(r, 1000));
    const mb = treeMB(); peak = Math.max(peak, mb);
    console.log(`  ${label} ${i + 1}s  ${mb} MB`);
    if (mb > limitMB) { console.log('  OVER LIMIT'); return false; }
  }
  return true;
}
if (opened && await watch('idle', 10)) {
  const box = page.locator('.cm-content, textarea, [contenteditable=true]').first();
  console.log('  editable found:', await box.count());
  if (await box.count()) {
    await box.click(); await page.keyboard.type('hello', { delay: 100 });
    if (await watch('after typing', 20)) {
      await page.keyboard.press('Control+s');
      await watch('after Ctrl+S', 15);
    }
  }
}
console.log('  messages:', JSON.stringify(await page.evaluate(() => window.__log).catch(() => 'n/a')).slice(0, 400));
console.log(`RESULT opened=${opened} peakMB=${peak} seconds=${((Date.now() - t0) / 1000).toFixed(0)}`);
await browser.close().catch(() => {});
server.close();
process.exit(0);
