const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const {spawn, spawnSync} = require('node:child_process');
const template = require('./personal-sim-template');
const original = require('./tests/player-package-fixture')();
const updated = Buffer.from(original); updated[96] = 5;
const [mode, directory, when] = process.argv.slice(2);
if (mode === '--contending-writer') {
  const rename = fs.renameSync;
  fs.renameSync = function(from, to) {
    fs.writeFileSync(path.join(directory, 'ready-' + when), '');
    const other = path.join(directory, 'ready-' + (when === '1' ? '2' : '1'));
    const wait = new Int32Array(new SharedArrayBuffer(4)), deadline = Date.now() + 20000;
    while (!fs.existsSync(other)) {
      if (Date.now() >= deadline) throw Error('Concurrent writer did not reach publication.');
      Atomics.wait(wait, 0, 0, 30);
    }
    return rename(from, to);
  };
  template.store(path.join(directory, 'identity'), when === '1' ? updated : original, directory);
  process.exit(0);
}
if (mode === '--interrupt') {
  const rename = fs.renameSync;
  fs.renameSync = function(from, to) {
    if (when === 'before') process.exit(95);
    rename(from, to);
    process.exit(95);
  };
  template.store(path.join(directory, 'identity'), updated, directory);
  throw Error('No commit rename observed.');
}
function legacy(identity, storage) {
  const record = template.paths(identity, storage);
  const key = crypto.randomBytes(32);
  fs.writeFileSync(record.keyFile, key);
  fs.writeFileSync(record.packageFile, original);
  fs.writeFileSync(record.sealFile, JSON.stringify({version: 1, hmac: crypto.createHmac('sha256', key).update(original).digest('hex')}));
}
const failures = [];
for (const previous of ['none', 'legacy', 'current']) for (const cut of ['before', 'after']) {
  const storage = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-cas-atomic-'));
  try {
    const identity = path.join(storage, 'identity');
    if (previous === 'legacy') {
      legacy(identity, storage);
      assert.deepEqual(template.read(identity, storage), original, 'existing profile can be read without migration');
    }
    if (previous === 'current') template.store(identity, original, storage);
    const result = spawnSync(process.execPath, [__filename, '--interrupt', storage, cut], {windowsHide: true, timeout: 15000});
    assert.equal(result.status, 95);
    const actual = template.read(identity, storage);
    const expected = cut === 'after' ? updated : previous === 'none' ? null : original;
    if (actual === null ? expected !== null : !expected || !actual.equals(expected)) failures.push(previous + '/' + cut);
    template.store(identity, updated, storage);
    assert.deepEqual(template.read(identity, storage), updated, 'a later save succeeds after interruption');
    assert.equal(fs.readdirSync(storage).length, 1, 'next save retires obsolete committed and abandoned generations');
  } finally {
    if (path.dirname(storage) !== path.resolve(os.tmpdir()) || !path.basename(storage).startsWith('ts3-cas-atomic-')) throw Error('Unexpected fixture path.');
    fs.rmSync(storage, {recursive: true, force: true});
  }
}
assert.deepEqual(failures, [], 'incomplete CAS commits lost or substituted the current model');
async function competingWrites() {
  const storage = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-cas-concurrent-'));
  try {
    const results = await Promise.allSettled(['1', '2'].map(id => new Promise((resolve, reject) => {
      const worker = spawn(process.execPath, [__filename, '--contending-writer', storage, id], {windowsHide: true, stdio: 'inherit'});
      worker.once('error', reject);
      worker.once('exit', code => code === 0 ? resolve() : reject(Error('Writer exit ' + code)));
    })));
    for (const result of results) if (result.status === 'rejected') throw result.reason;
    const identity = path.join(storage, 'identity'), current = template.read(identity, storage);
    assert.equal(template.paths(identity, storage).generation, 2);
    assert.ok(current && (current.equals(original) || current.equals(updated)));
  } finally {
    if (path.dirname(storage) !== path.resolve(os.tmpdir()) || !path.basename(storage).startsWith('ts3-cas-concurrent-')) throw Error('Unexpected fixture path.');
    fs.rmSync(storage, {recursive: true, force: true});
  }
}
competingWrites().then(() => console.log('Atomic CAS saves: first, legacy migration, replacements, six process exits, pending cleanup and concurrent writers passed.'))
  .catch(error => {console.error(error); process.exitCode = 1;});
