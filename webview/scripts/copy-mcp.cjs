// Copies the MDZip MCP server (one bundled file) into the extension, so
// Copilot can use it without installing anything (see McpSetup.cs).
const fs = require('fs');
const path = require('path');
const dir = path.dirname(require.resolve('@mdzip/mcp-server/package.json'));
const out = path.join(__dirname, '../../src/MDZip.VisualStudio/Mcp');
fs.mkdirSync(out, { recursive: true });
for (const name of ['mdzip-mcp-server.js', 'THIRD_PARTY_NOTICES.md']) fs.copyFileSync(path.join(dir, 'dist', name), path.join(out, name));
fs.copyFileSync(path.join(dir, 'LICENSE'), path.join(out, 'LICENSE'));
const version = require(path.join(dir, 'package.json')).version;
fs.writeFileSync(path.join(out, 'VERSION'), version + '\n');
console.log('MCP server', version, '->', path.relative(process.cwd(), out));
