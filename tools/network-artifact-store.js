const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {TextDecoder} = require('node:util');
const {validatePlayerPackage} = require('./player-package-guard');

const sha256 = bytes => crypto.createHash('sha256').update(bytes).digest('hex');
function httpError(status, message) { return Object.assign(new Error(message), {status}); }
function safeRelative(value) {
  if (typeof value !== 'string' || !value || value.length > 512 || /[\\:\x00-\x1f\x7f%]/.test(value)) throw httpError(400, 'invalid-relative-path');
  const pieces = value.split('/');
  if (pieces.some(piece => !piece || piece === '.' || piece === '..' || piece.endsWith('.') || piece.endsWith(' ') || /[<>"|?*]/.test(piece) || /^(con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$)/i.test(piece))) throw httpError(400, 'invalid-relative-path');
  return pieces.join('/');
}
function containedPath(root, key) {
  const full = path.resolve(root, ...safeRelative(key).split('/'));
  const relative = path.relative(root, full);
  if (!relative || relative.startsWith('..' + path.sep) || path.isAbsolute(relative)) throw httpError(400, 'path-escaped-root');
  let current = root;
  for (const piece of relative.split(path.sep)) {
    current = path.join(current, piece);
    if (fs.existsSync(current) && fs.lstatSync(current).isSymbolicLink()) throw httpError(400, 'links-are-not-supported');
  }
  return full;
}
function wireHash(text) {
  // FNV-1a over UTF-16 code units, exactly like the managed wire codec.
  // prime = 0x100000001b3; keep two uint32 limbs so large payloads do not
  // allocate BigInts for every character on the server's event-loop thread.
  let high = 0xcbf29ce4, low = 0x84222325;
  for (let index = 0; index < text.length; ++index) {
    low ^= text.charCodeAt(index);
    // Split the low product to obtain the carry with integer shifts. Each
    // partial product is below 2^25; the carry and result remain exact.
    const bottom = (low & 0xffff) * 0x1b3;
    const top = (low >>> 16) * 0x1b3 + (bottom >>> 16);
    high = (Math.imul(high, 0x1b3) + (low << 8) + (top >>> 16)) >>> 0;
    low = ((top & 0xffff) << 16) | (bottom & 0xffff);
  }
  return ((BigInt(high) << 32n) | BigInt(low >>> 0)).toString();
}
const wireTokenLimit = 200000;
function scanWireTokens(text, limit, values) {
  let offset = 0, count = 0;
  while (offset < text.length) {
    const start = offset;
    let size = 0;
    while (offset - start < 8) {
      const digit = text.charCodeAt(offset) - 48;
      if (!(digit >= 0 && digit <= 9)) break;
      size = size * 10 + digit;
      ++offset;
    }
    if (offset === start || text.charCodeAt(offset++) !== 58) throw httpError(422, 'invalid-wire-token');
    if (offset + size > text.length || count >= limit) throw httpError(422, 'invalid-wire-token-bound');
    if (values) values.push(text.slice(offset, offset + size));
    offset += size;
    ++count;
  }
}
function wireTokens(text, limit = wireTokenLimit) {
  const values = [];
  scanWireTokens(text, limit, values);
  return values;
}
function uploadOwnedBy(key, slot, incarnation) {
  const sim = (0x5453335000000000n + BigInt(slot)).toString();
  if (incarnation !== undefined) {
    if (key === `player-${slot}-${incarnation}.package`) return true;
    const match = new RegExp(`^(?:actions/${sim}-([1-9][0-9]*)\\.(?:wire|travel|claims)|actions/relationship-${slot}-([1-9][0-9]*)\\.wire|actions/(?:buy|walls)-${sim}-([1-9][0-9]*)\\.wire|(?:inventory|events|state|checkpoints)/${sim}-([1-9][0-9]*)\\.(?:wire|package))$`).exec(key);
    const revision = match && match.slice(1).find(Boolean);
    return Boolean(revision && (BigInt(revision) >> 32n) === BigInt(incarnation));
  }
  return key === `player-${slot}.package` ||
    new RegExp(`^actions/${sim}-[1-9][0-9]*\\.(wire|travel)$`).test(key) ||
    new RegExp(`^actions/relationship-${slot}-[1-9][0-9]*\\.wire$`).test(key) ||
    new RegExp(`^inventory/${sim}-[1-9][0-9]*\\.(wire|package)$`).test(key) ||
    new RegExp(`^events/${sim}-[1-9][0-9]*\\.wire$`).test(key);
}
function artifactChecksum(key, bytes) {
  const maximum = key.endsWith('.package') ? 64 * 1024 * 1024 : 4 * 1024 * 1024;
  if (!bytes.length || bytes.length > maximum) throw httpError(413, 'artifact-size-limit');
  if (key.endsWith('.package')) return null;
  let text;
  try { text = new TextDecoder('utf-8', {fatal: true}).decode(bytes); } catch { throw httpError(422, 'invalid-utf8-artifact'); }
  if (text.length > 2097152) throw httpError(413, 'wire-text-limit');
  scanWireTokens(text, wireTokenLimit);
  return wireHash(text);
}
function createArtifactStore(root, {maxBytes = 1024 * 1024 * 1024, strictPackages = false} = {}) {
  root = path.resolve(root); fs.mkdirSync(root, {recursive: true});
  if (fs.lstatSync(root).isSymbolicLink()) throw httpError(400, 'storage-root-is-link');
  const entries = new Map(); let storedBytes = 0;
  const indexFile = path.join(root, '.index.jsonl');
  if (fs.existsSync(indexFile)) for (const line of fs.readFileSync(indexFile, 'utf8').split('\n').filter(Boolean)) {
    const record = JSON.parse(line), key = safeRelative(record.key);
    if (entries.has(key) || !Number.isSafeInteger(record.size) || record.size < 1 || !/^[a-f0-9]{64}$/.test(record.sha256)) throw Error('Corrupt artifact index.');
    const filename = containedPath(root, key), bytes = fs.readFileSync(filename);
    if (bytes.length !== record.size || sha256(bytes) !== record.sha256) throw Error('Stored artifact index integrity failed.');
    if (artifactChecksum(key, bytes) !== record.checksum) throw Error('Stored artifact checksum integrity failed.');
    if (strictPackages && key.endsWith('.package')) validatePlayerPackage(bytes);
    entries.set(key, {...record, path: filename}); storedBytes += record.size;
  }
  function putInternal(key, bytes, expectedHash) {
    key = safeRelative(key);
    const maximum = key.endsWith('.package') ? (strictPackages ? 2 : 64) * 1024 * 1024 : 4 * 1024 * 1024;
    if (!bytes.length || bytes.length > maximum) throw httpError(413, 'artifact-size-limit');
    if (!/^[a-f0-9]{64}$/.test(expectedHash || '')) throw httpError(400, 'sha256-header-required');
    const hash = sha256(bytes);
    if (hash !== expectedHash) throw httpError(422, 'artifact-sha256-mismatch');
    const existing = entries.get(key);
    if (existing) {
      if (existing.sha256 !== hash) throw httpError(409, 'immutable-artifact-conflict');
      return {created: false, ...existing};
    }
    if (storedBytes + bytes.length > maxBytes || entries.size >= 65536) throw httpError(507, 'room-storage-limit');
    const checksum = artifactChecksum(key, bytes);
    if (strictPackages && key.endsWith('.package')) validatePlayerPackage(bytes);
    const target = containedPath(root, key); fs.mkdirSync(path.dirname(target), {recursive: true});
    // This store belongs to one server/session. Check/rename is synchronous,
    // so no HTTP request can expose a partially written committed artifact.
    if (fs.existsSync(target)) {
      // A crash or failed index append can leave the complete renamed file.
      // Only an authenticated retry of the exact content may finish its commit.
      const orphan = fs.readFileSync(target);
      if (orphan.length !== bytes.length || sha256(orphan) !== hash) throw httpError(409, 'unindexed-artifact-conflict');
    } else {
      const temporary = target + '.upload-' + crypto.randomUUID();
      try { fs.writeFileSync(temporary, bytes, {flag: 'wx'}); fs.renameSync(temporary, target); }
      finally { if (fs.existsSync(temporary)) fs.unlinkSync(temporary); }
    }
    const entry = {key, size: bytes.length, sha256: hash, checksum, path: target};
    fs.appendFileSync(indexFile, JSON.stringify({key, size: entry.size, sha256: hash, checksum}) + '\n');
    entries.set(key, entry); storedBytes += bytes.length;
    return {created: true, ...entry};
  }
  function put(key, bytes, expectedHash, identity) {
    const slot = typeof identity === 'object' ? identity.slot : identity;
    const incarnation = typeof identity === 'object' ? identity.incarnation : undefined;
    if (!uploadOwnedBy(safeRelative(key), slot, incarnation)) throw httpError(403, 'artifact-owner-or-incarnation-mismatch');
    return putInternal(key, bytes, expectedHash);
  }
  function putServer(key, bytes) {
    if (!/^control\/repair-\d+-\d+\.wire$/.test(key)) throw httpError(403, 'invalid-server-artifact');
    return putInternal(key, bytes, sha256(bytes));
  }
  function get(key) { return entries.get(safeRelative(key)) || null; }
  function read(key) {
    const entry = get(key); if (!entry) throw httpError(404, 'artifact-not-found');
    const bytes = fs.readFileSync(containedPath(root, entry.key));
    if (bytes.length !== entry.size || sha256(bytes) !== entry.sha256) throw httpError(500, 'stored-artifact-integrity-failed');
    return {entry, bytes};
  }
  return {root, entries, put, putServer, get, read};
}

function worldManifest(directory) {
  const root = path.resolve(directory);
  if (!fs.statSync(root).isDirectory() || fs.lstatSync(root).isSymbolicLink()) throw Error('World directory must be a real save directory.');
  const files = [];
  function walk(relative) {
    const folder = relative ? containedPath(root, relative) : root;
    for (const entry of fs.readdirSync(folder, {withFileTypes: true}).sort((a, b) => a.name.localeCompare(b.name))) {
      const key = relative ? `${relative}/${entry.name}` : entry.name;
      const full = containedPath(root, key), info = fs.lstatSync(full);
      if (info.isSymbolicLink()) throw Error('World save may not contain links.');
      if (info.isDirectory()) walk(key);
      else if (info.isFile()) {
        if (info.size > 64 * 1024 * 1024) throw Error(`World file exceeds 64MiB: ${key}`);
        files.push({path: key, size: info.size, sha256: sha256(fs.readFileSync(full))});
      } else throw Error('World save contains an unsupported file type.');
    }
  }
  walk('');
  if (!files.some(file => file.path === 'Meta.data')) throw Error('World save is missing Meta.data.');
  return {root, files, sha256: sha256(JSON.stringify(files))};
}
module.exports = {sha256, httpError, safeRelative, containedPath, wireHash, wireTokens, uploadOwnedBy, createArtifactStore, worldManifest};
