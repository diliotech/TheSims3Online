const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const {execFileSync} = require('node:child_process');
const template = require('./personal-sim-template');

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-personal-sim-test-'));
const storage = path.join(root, 'saved-sims');
const identity = path.join(root, 'identity');
const game = path.join(root, 'game');
const cache = path.join(root, 'cache');
fs.mkdirSync(path.join(game, 'Library'), {recursive: true});
fs.mkdirSync(cache);
const bytes = require('./tests/player-package-fixture')();
const client = {identityDocuments: identity, documents: game, sessionDirectory: cache,
  identity: {slot: 1, incarnation: 2, restoring: false}};
try {
  assert.equal(template.stage(client, game, storage), false);
  const exportFile = path.join(cache, 'player-1-2.package');
  fs.writeFileSync(exportFile, bytes.subarray(0, 100));
  const finishExport = template.watch(client, game, storage);
  assert.equal(template.read(identity, storage), null, 'a partial native copy is never committed');
  fs.writeFileSync(exportFile, bytes);
  finishExport();
  assert.deepEqual(template.read(identity, storage), bytes);
  template.store(identity, bytes, storage);
  assert.deepEqual(template.read(identity, storage), bytes);
  assert.equal(template.stage(client, game, storage), true);
  assert.deepEqual(fs.readFileSync(path.join(game, 'Library', template.STAGED_NAME)), bytes);
  assert.equal(template.stage({...client, identity: {...client.identity, restoring: true}}, game, storage), false);
  const record = template.paths(identity, storage);
  const readFile = fs.readFileSync;
  fs.readFileSync = function(file, ...args) {
    if (file === record.packageFile) throw Object.assign(Error('simulated sharing violation'), {code: 'EBUSY'});
    return readFile(file, ...args);
  };
  try { assert.throws(() => template.read(identity, storage), {code: 'EBUSY'}); }
  finally { fs.readFileSync = readFile; }
  assert.deepEqual(template.read(identity, storage), bytes, 'a temporary read failure preserves the model');
  if (process.platform === 'win32') execFileSync('attrib.exe', ['-h', record.packageFile], {windowsHide: true});
  const edited = Buffer.from(bytes); edited[96] ^= 1; fs.writeFileSync(record.packageFile, edited);
  assert.equal(template.read(identity, storage), null);
  assert.equal(fs.existsSync(record.packageFile), false);
  template.store(identity, bytes, storage);
  fs.unlinkSync(path.join(cache, 'player-1-2.package'));
  fs.writeFileSync(path.join(game, template.REJECTED_NAME), '');
  const stop = template.watch(client, game, storage);
  assert.equal(fs.existsSync(record.packageFile), false);
  assert.equal(fs.existsSync(path.join(game, 'Library', template.STAGED_NAME)), false);
  fs.writeFileSync(path.join(cache, 'player-1-2.package'), bytes);
  stop();
  assert.equal(template.read(identity, storage), null, 'a random fallback after rejection cannot become a CAS model');
  const startup = path.join(root, 'startup-game');
  const startupStorage = path.join(root, 'startup-sims');
  fs.mkdirSync(path.join(startup, 'Library'), {recursive: true});
  const options = {storageRoot: startupStorage};
  assert.deepEqual(template.prepareStartup(client, startup, options), {openCas: true, staged: false});
  template.store(identity, bytes, startupStorage);
  assert.deepEqual(template.prepareStartup(client, startup, options), {openCas: false, staged: true});
  fs.unlinkSync(path.join(startup, 'Library', template.STAGED_NAME));
  assert.deepEqual(template.prepareStartup(client, startup, {...options, recoverPersonalSim: false}), {openCas: true, staged: false});
  assert.deepEqual(template.prepareStartup(client, startup, {...options, recoverPersonalSim: false, openCasWhenNoSavedSim: false}), {openCas: false, staged: false});
  assert.deepEqual(template.prepareStartup(client, startup, {...options, openCasWhenNoSavedSim: false}), {openCas: false, staged: true});
  fs.unlinkSync(path.join(startup, 'Library', template.STAGED_NAME));
  assert.deepEqual(template.prepareStartup({...client, identity: {...client.identity, restoring: true}}, startup, options), {openCas: false, staged: false});
  const startupRecord = template.paths(identity, startupStorage);
  if (process.platform === 'win32') execFileSync('attrib.exe', ['-h', startupRecord.packageFile], {windowsHide: true});
  const tampered = Buffer.from(bytes); tampered[96] ^= 1; fs.writeFileSync(startupRecord.packageFile, tampered);
  assert.deepEqual(template.prepareStartup(client, startup, options), {openCas: false, staged: false});
  assert.equal(template.read(identity, startupStorage), null);
  const noCapture = template.watch(client, startup, startupStorage, {capture: false});
  noCapture();
  assert.equal(template.read(identity, startupStorage), null);
  // A late rejection from a different room only refers to its own staged bytes.
  template.store(identity, bytes, startupStorage);
  template.stage(client, startup, startupStorage);
  template.store(identity, edited, startupStorage);
  fs.writeFileSync(path.join(startup, template.REJECTED_NAME), '');
  template.watch(client, startup, startupStorage, {capture: false})();
  assert.deepEqual(template.read(identity, startupStorage), edited);
  console.log('Personal Sim: CAS routes, capture only after CAS, recovery bypass and tamper rejection passed.');
} finally {
  if (path.dirname(root) !== os.tmpdir() || !path.basename(root).startsWith('ts3-personal-sim-test-')) throw Error('Unsafe test cleanup.');
  fs.rmSync(root, {recursive: true, force: true});
}
