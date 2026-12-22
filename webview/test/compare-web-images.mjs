// Runs the compare page with its real Content-Security-Policy in headless
// Chromium, with a fake Visual Studio host. A rendered comparison of a file
// with images from the web: compare.html blocks them and reports how many
// (Visual Studio's bar); compare-web-images.html, the page a tab loads after
// Show Images or with Show images from the web on, loads them and reports none.
// The web is faked: every https image is answered with a small PNG.
// Usage: node test/compare-web-images.mjs
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.PLAYWRIGHT_PATH ?? 'playwright');
const webDir = path.resolve(import.meta.dirname, '../../src/MDZip.VisualStudio/WebView');
const archive = fs.readFileSync(path.join(import.meta.dirname, 'fixtures/web-images.mdz'));
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');

const shim = `<script>
window.__log = []; window.__listeners = [];
window.chrome = { webview: { postMessage(m) { window.__log.push(m); }, addEventListener(t, l) { window.__listeners.push(l); } } };
window.__send = (data) => window.__listeners.forEach(l => l({ data, additionalObjects: [] }));
</script>`;
let origin;
const server = http.createServer((req, res) => {
  const name = new URL(req.url, 'http://x').pathname.slice(1);
  if (name === 'v/after') { res.writeHead(200).end(archive); return; }
  const full = path.join(webDir, name);
  if (!full.startsWith(webDir) || !fs.existsSync(full)) { res.writeHead(404).end(); return; }
  let body = fs.readFileSync(full);
  // The page's own CSP, with this server standing in for https://mdzip.vs and https://mdzip-file.vs.
  if (name.endsWith('.html')) body = Buffer.from(body.toString().replaceAll('https://mdzip.vs', origin).replaceAll('https://mdzip-file.vs', origin).replace('<head>', '<head>' + shim));
  res.writeHead(200, { 'Content-Type': name.endsWith('.js') ? 'text/javascript' : 'text/html' }).end(body);
});
await new Promise((r) => server.listen(0, r));
origin = `http://localhost:${server.address().port}`;
const browser = await chromium.launch();

let failures = 0;
const check = (ok, what) => { console.log((ok ? '  ok   ' : '  FAIL ') + what); if (!ok) failures++; };
const look = { colorScheme: 'dark' };
const diff = { type: 'diff', before: { label: 'Last commit', fileName: 'web-images.mdz', missingMessage: 'Not in the last commit.' }, after: { label: 'Working copy', fileName: 'web-images.mdz', url: '/v/after' }, rendered: true, ...look };

async function run(pageName) {
  const page = await browser.newPage({ viewport: { width: 1400, height: 900 } });
  await page.route(/^https:\/\//, (route) => route.fulfill({ status: 200, contentType: 'image/png', body: png }));
  await page.goto(`${origin}/${pageName}`);
  await page.waitForFunction(() => window.__log.some((m) => m.type === 'ready'));
  await page.evaluate((m) => window.__send(m), diff);
  await page.waitForFunction(() => document.querySelectorAll('img[src^="https:"]').length > 0, null, { timeout: 30000 });
  await page.waitForTimeout(1500);
  const result = await page.evaluate(() => {
    const imgs = [...document.querySelectorAll('img[src^="https:"]')];
    return {
      srcs: [...new Set(imgs.map((i) => i.src))],
      loaded: imgs.filter((i) => i.complete && i.naturalWidth > 0).length,
      reports: window.__log.filter((m) => m.type === 'blockedImages').map((m) => m.count),
      errors: window.__log.filter((m) => m.type === 'error').map((m) => m.message),
    };
  });
  await page.close();
  return result;
}

console.log('compare.html (images from the web blocked)');
const off = await run('compare.html');
check(off.errors.length === 0, 'no errors ' + off.errors.join('; '));
check(off.srcs.length > 0, `the comparison shows images from the web (${off.srcs.length})`);
check(off.loaded === 0, 'none of them load');
check(off.reports.at(-1) === off.srcs.length, `it reports ${off.reports.at(-1)} blocked, one per address`);

console.log('compare-web-images.html (Show Images)');
const on = await run('compare-web-images.html');
check(on.errors.length === 0, 'no errors ' + on.errors.join('; '));
check(on.srcs.length === off.srcs.length && on.loaded >= on.srcs.length, `they load (${on.loaded})`);
check(!on.reports.some((n) => n > 0), 'it reports none blocked');

await browser.close();
server.close();
console.log(failures ? `${failures} failed` : 'All passed');
process.exit(failures ? 1 : 0);
