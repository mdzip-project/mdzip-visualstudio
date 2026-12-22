// Writes WebView/index-web-images.html and compare-web-images.html: the
// editor and compare pages with images from the web allowed by their
// Content-Security-Policy. A tab loads one of them instead when Tools >
// Options > MDZip says to show them, or after Show Images on its bar
// (WebImagesBar in WebImagesNotice.cs). A meta CSP can't be loosened once the
// page has loaded, so each takes a page of its own.
const fs = require('fs');
const path = require('path');
const dir = path.join(__dirname, '../../src/MDZip.VisualStudio/WebView');
const blocked = 'img-src data: blob: https://mdzip.vs;';
for (const page of ['index', 'compare']) {
  const html = fs.readFileSync(path.join(dir, page + '.html'), 'utf8');
  if (!html.includes(blocked)) throw new Error(page + ".html's Content-Security-Policy has no '" + blocked + "' to change");
  fs.writeFileSync(path.join(dir, page + '-web-images.html'), html.replace(blocked, 'img-src data: blob: https://mdzip.vs https:;'));
  console.log(page + '-web-images.html written');
}
