const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const root = path.resolve(__dirname, '..');
const file = path.join(root, 'release', 'TS3MultiplayerObservation-v35.package');
const manifestFile = path.join(root, 'release', 'manifest.json');
const manifest = JSON.parse(fs.readFileSync(manifestFile, 'utf8'));
const bytes = fs.readFileSync(file);
require('../tools/embed-nointro').verifyEmbeddedNoIntro(file);
manifest.includesNoIntro = true;
manifest.bytes = bytes.length;
manifest.sha256 = crypto.createHash('sha256').update(bytes).digest('hex');
fs.writeFileSync(manifestFile, `${JSON.stringify(manifest, null, 2)}\n`);
console.log(`Release mod manifest: ${manifest.bytes} bytes, SHA-256 ${manifest.sha256}`);
