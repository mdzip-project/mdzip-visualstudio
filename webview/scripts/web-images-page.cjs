// Writes WebView/index-web-images.html: the editor page with images from the
// web allowed by its Content-Security-Policy. An editor tab loads it instead
// of index.html when Tools > Options > MDZip says to show them, or after Show
// Images on its bar (MdzEditorPane.cs). A meta CSP can't be loosened once the
// page has loaded, so it takes a page of its own.
const fs = require('fs');
const path = require('path');
const dir = path.join(__dirname, '../../src/MDZip.VisualStudio/WebView');
const blocked = 'img-src data: blob: https://mdzip.vs;';
const html = fs.readFileSync(path.join(dir, 'index.html'), 'utf8');
if (!html.includes(blocked)) throw new Error("index.html's Content-Security-Policy has no '" + blocked + "' to change");
fs.writeFileSync(path.join(dir, 'index-web-images.html'), html.replace(blocked, 'img-src data: blob: https://mdzip.vs https:;'));
console.log('index-web-images.html written');
