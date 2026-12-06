const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const root = path.resolve(__dirname, '..');
const name = 'TS3MultiplayerObservation-v35.package';
const source = path.join(root, 'artifacts', name);
require('./embed-nointro').verifyEmbeddedNoIntro(source);
const destination = path.join(root, 'release', name);
const manifest = path.join(root, 'release', 'manifest.json');
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const bytes = fs.readFileSync(source);
fs.mkdirSync(path.dirname(destination), {recursive: true});
const result = {file: `release/${name}`, bytes: bytes.length, sha256: hash(bytes),
  source: 'artifacts/' + name, includesNoIntro: true,
  scope: 'Multiplayer mod with all 14 reviewed NoIntroMaxis video replacements and 23 STBL locale tables, with English fallback for untranslated strings.'};
const existing = fs.existsSync(manifest) ? JSON.parse(fs.readFileSync(manifest, 'utf8')) : null;
if (existing && existing.file !== result.file) throw Error('O manifesto aponta para outro package.');
if (fs.existsSync(destination) && !fs.readFileSync(destination).equals(bytes)) {
  if (!existing || hash(fs.readFileSync(destination)) !== existing.sha256 || !fs.existsSync(path.join(root, 'artifacts', name)))
    throw Error('O package da release difere do build local. Revise a nova versao antes de substitui-lo.');
  fs.copyFileSync(source, destination);
} else if (!fs.existsSync(destination)) fs.copyFileSync(source, destination, fs.constants.COPYFILE_EXCL);
fs.writeFileSync(manifest, JSON.stringify(result, null, 2) + '\n');
if (hash(fs.readFileSync(destination)) !== result.sha256) throw Error('Copia do package nao confere.');
console.log(`${result.file} ${result.bytes} bytes SHA-256 ${result.sha256}`);
