const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');
const {execFileSync} = require('node:child_process');
const {validatePlayerPackage} = require('./player-package-guard');

const STAGED_NAME = 'TS3MP_personal_template.package';
const REJECTED_NAME = 'TS3MP-template-rejected.flag';

function recordAt(root, id, generation, directory) {
  const prefix = generation ? 'sim' : id;
  return {root, id, generation, directory, packageFile: path.join(directory, prefix + '.package'),
    sealFile: path.join(directory, prefix + '.json'), keyFile: path.join(directory, prefix + '.key')};
}

function records(root, id, cleanupPending = false) {
  const result = [recordAt(root, id, 0, root)];
  if (!fs.existsSync(root)) return result;
  for (const item of fs.readdirSync(root, {withFileTypes: true})) {
    if (!item.isDirectory() || !item.name.startsWith(id + '.')) continue;
    const suffix = item.name.slice(id.length + 1);
    if (/^[1-9]\d{0,14}$/.test(suffix)) result.push(recordAt(root, id, Number(suffix), path.join(root, item.name)));
    else if (cleanupPending) {
      const owner = /^pending-([1-9]\d{0,9})-[A-Za-z0-9]{6}$/.exec(suffix);
      if (!owner) continue;
      try {process.kill(Number(owner[1]), 0);} catch (error) {
        if (error.code === 'ESRCH') removeRecord(recordAt(root, id, 1, path.join(root, item.name)));
      }
    }
  }
  return result.sort((a, b) => b.generation - a.generation);
}

function paths(identityDocuments, storageRoot = path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), '.local', 'share'), 'TS3Multiplayer', 'saved-sims')) {
  const id = crypto.createHash('sha256').update(path.resolve(identityDocuments).toLowerCase()).digest('hex');
  return records(path.resolve(storageRoot), id)[0];
}

function checkedFile(file) {
  const stat = fs.lstatSync(file);
  if (!stat.isFile() || stat.isSymbolicLink() || stat.size > 2 * 1024 * 1024) throw Error('personal-sim-invalid-file');
  return fs.readFileSync(file);
}

function seal(key, bytes) {return crypto.createHmac('sha256', key).update(bytes).digest('hex');}

function removeRecord(record) {
  for (const file of [record.packageFile, record.sealFile, record.keyFile]) {
    try {
      if (path.dirname(file) !== record.directory) throw Error('personal-sim-invalid-path');
      unhide(file);
      fs.unlinkSync(file);
    } catch (error) {if (error.code !== 'ENOENT') throw error;}
  }
  if (record.generation) {
    try {fs.rmdirSync(record.directory);} catch (error) {if (error.code !== 'ENOENT') throw error;}
  }
}

function discard(record) {
  // An older generation may still be present if its writer exited just after commit.
  // Remove oldest first so rejecting a model can never reactivate an earlier one.
  for (const old of records(record.root, record.id).reverse()) {
    if (old.generation <= record.generation) removeRecord(old);
  }
}

function hide(file) {
  if (process.platform === 'win32') execFileSync('attrib.exe', ['+h', file], {windowsHide: true, stdio: 'ignore'});
}

function unhide(file) {
  if (process.platform === 'win32' && fs.existsSync(file)) execFileSync('attrib.exe', ['-h', file], {windowsHide: true, stdio: 'ignore'});
}

function read(identityDocuments, storageRoot) {
  const record = paths(identityDocuments, storageRoot);
  if (!record.generation && !fs.existsSync(record.packageFile)) return null;
  try {
    const bytes = checkedFile(record.packageFile);
    validatePlayerPackage(bytes);
    const key = checkedFile(record.keyFile);
    if (key.length !== 32) throw Error('personal-sim-invalid-key');
    const metadata = JSON.parse(checkedFile(record.sealFile).toString('utf8'));
    const expected = seal(key, bytes);
    if (metadata.version !== 1 || !/^[a-f0-9]{64}$/.test(metadata.hmac || '') ||
        !crypto.timingSafeEqual(Buffer.from(expected, 'hex'), Buffer.from(metadata.hmac, 'hex')))
      throw Error('personal-sim-seal-mismatch');
    return bytes;
  } catch (error) {
    // The next writer may have finished publishing and retired this generation
    // after our directory lookup but before we finished opening its three files.
    if (error.code === 'ENOENT' && paths(identityDocuments, storageRoot).generation !== record.generation)
      return read(identityDocuments, storageRoot);
    // A sharing violation or disk I/O failure says nothing about the model's integrity.
    if (error.code && error.code !== 'ENOENT') throw error;
    discard(record);
    console.warn(`Modelo pessoal do Sim descartado: ${error.message}`);
    return null;
  }
}

function store(identityDocuments, bytes, storageRoot) {
  validatePlayerPackage(bytes);
  const {root, id} = paths(identityDocuments, storageRoot);
  fs.mkdirSync(root, {recursive: true, mode: 0o700});
  const directory = fs.mkdtempSync(path.join(root, id + '.pending-' + process.pid + '-'));
  const pending = recordAt(root, id, 1, directory);
  const key = crypto.randomBytes(32);
  const options = {flag: 'wx', mode: 0o600, flush: true};
  let published = false;
  try {
    fs.writeFileSync(pending.packageFile, bytes, options);
    fs.writeFileSync(pending.keyFile, key, options);
    fs.writeFileSync(pending.sealFile, JSON.stringify({version: 1, hmac: seal(key, bytes)}) + '\n', options);
    for (const file of [root, directory, pending.packageFile, pending.keyFile, pending.sealFile]) hide(file);
    for (;;) {
      const previous = records(root, id, true), generation = previous[0].generation + 1;
      if (generation >= 1e15) throw Error('personal-sim-generation-limit');
      const destination = path.join(root, id + '.' + generation);
      try {fs.renameSync(directory, destination);}
      catch (error) {
        if (['EEXIST', 'ENOTEMPTY', 'EPERM', 'EACCES'].includes(error.code) && records(root, id)[0].generation >= generation) continue;
        throw error;
      }
      published = true;
      // Only retire generations visible before this publication. A concurrent
      // CAS writer may have published another complete model in the meantime.
      for (const old of previous) {
        try {removeRecord(old);} catch (error) {console.warn(`Modelo anterior do CAS preservado: ${error.message}`);}
      }
      return recordAt(root, id, generation, destination);
    }
  } finally { if (!published) removeRecord(pending); }
}

function stage(client, gameDirectory, storageRoot) {
  if (client.identity.restoring) return false;
  const bytes = read(client.identityDocuments || client.documents, storageRoot);
  if (!bytes) return false;
  fs.writeFileSync(path.join(gameDirectory, 'Library', STAGED_NAME), bytes, {flag: 'wx'});
  return true;
}

function prepareStartup(client, gameDirectory, {recoverPersonalSim = true, openCasWhenNoSavedSim = true, storageRoot} = {}) {
  if (client.identity.restoring) return {openCas: false, staged: false};
  const identity = client.identityDocuments || client.documents;
  const record = recoverPersonalSim && paths(identity, storageRoot);
  const hadPackage = record && (record.generation > 0 || fs.existsSync(record.packageFile));
  const staged = recoverPersonalSim && stage(client, gameDirectory, storageRoot);
  return {openCas: openCasWhenNoSavedSim && !hadPackage, staged};
}

function watch(client, gameDirectory, storageRoot, {capture = true} = {}) {
  if (client.identity.restoring) return () => {};
  const source = path.join(client.sessionDirectory, `player-${client.identity.slot}-${client.identity.incarnation}.package`);
  const rejected = path.join(gameDirectory, REJECTED_NAME);
  let finished = false, lastError = null;
  function poll() {
    if (finished) return;
    if (fs.existsSync(rejected)) {
      const staged = path.join(gameDirectory, 'Library', STAGED_NAME);
      if (fs.existsSync(staged)) {
        const rejectedBytes = checkedFile(staged);
        const current = paths(client.identityDocuments || client.documents, storageRoot);
        try {
          if (checkedFile(current.packageFile).equals(rejectedBytes)) discard(current);
        } catch (error) {if (error.code !== 'ENOENT') throw error;}
        fs.unlinkSync(staged);
      }
      finished = true;
      console.warn('Modelo pessoal do Sim rejeitado pelo jogo; um Sim aleatorio sera criado.');
    } else if (capture && fs.existsSync(source)) {
      // The native export copies directly to this name. Seeing it does not mean
      // Windows has finished writing the DBPF index at the end of the file.
      store(client.identityDocuments || client.documents, checkedFile(source), storageRoot);
      finished = true;
      console.log('Sim criado no CAS salvo como modelo pessoal.');
    }
  }
  function guardedPoll() {
    try {poll();} catch (error) {
      if (lastError !== error.message) console.warn(`Modelo pessoal do Sim: ${error.message}`);
      lastError = error.message;
    }
  }
  const timer = setInterval(guardedPoll, 1000);
  guardedPoll();
  return () => {guardedPoll(); clearInterval(timer);};
}

module.exports = {STAGED_NAME, REJECTED_NAME, paths, read, store, discard, stage, prepareStartup, watch};
