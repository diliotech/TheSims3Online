const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const root = path.resolve(__dirname, '..');
const release = path.join(root, 'release');
const files = [
  ['artifacts/native/TS3RingBridge.asi', 'release/TS3RingBridge.asi'],
  ['artifacts/native/TS3ChatOverlay-real.asi', 'release/TS3ChatOverlay.asi'],
  ['native/chat_overlay/chat-strings.txt', 'release/TS3ChatOverlay-strings.txt'],
  ['artifacts/native/TS3WindowLayout.exe', 'release/TS3WindowLayout.exe'],
  ['artifacts/chat-deps/imgui/LICENSE.txt', 'release/IMGUI-LICENSE.txt'],
  ['artifacts/chat-deps/minhook/LICENSE.txt', 'release/MINHOOK-LICENSE.txt'],
];
const hash = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
const words = fs.readFileSync(path.join(root, 'native/chat_overlay/chat-strings.txt'), 'utf8');
const sections = new Map();
let language;
for (const line of words.replace(/^\uFEFF/, '').split(/\r?\n/)) {
  if (!line || line.startsWith('#')) continue;
  if (line.startsWith('[') && line.endsWith(']')) {
    language = line.slice(1, -1);
    if (sections.has(language)) throw Error(`Duplicate chat language: ${language}`);
    sections.set(language, new Set());
  } else {
    const equal = line.indexOf('=');
    if (!sections.has(language) || equal < 1 || sections.get(language).has(line.slice(0, equal)))
      throw Error(`Invalid chat translation line: ${line}`);
    sections.get(language).add(line.slice(0, equal));
  }
}
const englishKeys = sections.get('en');
if (!englishKeys || [...sections.keys()].sort().join(',') !== 'en,es,pt-BR' ||
    [...sections.values()].some(keys => keys.size !== englishKeys.size || [...englishKeys].some(key => !keys.has(key))))
  throw Error('Chat translations need identical en, pt-BR and es keys.');
fs.mkdirSync(release, {recursive: true});
const manifest = path.join(release, 'native-manifest.json');
const previous = fs.existsSync(manifest) ? JSON.parse(fs.readFileSync(manifest, 'utf8')) : null;
const staged = [];
for (const [sourceRelative, targetRelative] of files) {
  const source = path.join(root, sourceRelative), target = path.join(root, targetRelative);
  const bytes = fs.readFileSync(source);
  if (fs.existsSync(target) && !fs.readFileSync(target).equals(bytes)) {
    const prior = previous?.files.find(item => item.file === targetRelative);
    const current = fs.readFileSync(target);
    if (!prior || prior.bytes !== current.length || prior.sha256 !== hash(current))
      throw Error(`Existing release file differs from the recorded manifest: ${targetRelative}`);
    fs.copyFileSync(source, target);
  } else if (!fs.existsSync(target)) fs.copyFileSync(source, target, fs.constants.COPYFILE_EXCL);
  staged.push({file: targetRelative, bytes: bytes.length, sha256: hash(bytes), source: sourceRelative});
}
const output = JSON.stringify({files: staged, scope: 'First-party native bridge, chat overlay and window layout; no game DLL or third-party ASI loader.'}, null, 2) + '\n';
fs.writeFileSync(manifest, output);
console.log(`Staged ${staged.length} native artifacts and notices in release/.`);
