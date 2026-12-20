// node dump.js <configPage.html> <text>... : prints JSON {text, version, level, mask, rows} per text
const fs = require('fs');
const html = fs.readFileSync(process.argv[2], 'utf8');
const a = html.indexOf('// ---- cleanyfin-qr begin'), b = html.indexOf('// ---- cleanyfin-qr end');
if (a < 0 || b < 0) throw new Error('QR encoder markers not found');
const CleanyfinQr = new Function(html.slice(a, b) + '\nreturn CleanyfinQr;')();
const out = [];
for (const text of process.argv.slice(3)) {
  const all = [];
  for (let mask = 0; mask < 8; mask++) all.push(CleanyfinQr.encode(text, mask).modules.map((r) => r.join('')));
  const best = CleanyfinQr.encode(text);
  out.push({ text, version: best.version, level: best.level, mask: best.mask, rows: best.modules.map((r) => r.join('')), masks: all, svg: CleanyfinQr.svg(text, 220) });
}
process.stdout.write(JSON.stringify(out));
