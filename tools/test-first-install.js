const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const {spawnSync} = require('node:child_process');

const root = path.resolve(__dirname, '..');
const tempRoot = path.resolve(os.tmpdir());
const fixture = fs.mkdtempSync(path.join(tempRoot, 'ts3mp-first-install-'));
const gameBin = path.join(fixture, 'Game', 'Bin');
const hash = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
try {
  fs.mkdirSync(gameBin, {recursive: true});
  const sourceBridge = path.join(root, 'artifacts/native/TS3RingBridge.asi');
  const sourceOverlay = path.join(root, 'artifacts/native/TS3ChatOverlay-real.asi');
  const sourceStrings = path.join(root, 'artifacts/native/TS3ChatOverlay-strings.txt');
  const env = {...process.env, TS3_GAME_EXE: path.join(gameBin, 'TS3W.exe'), TS3_MP_INSTALL_PROFILES: '[]'};
  const result = spawnSync(process.execPath, [path.join(root, 'tools/install-player-spawn.js')],
    {cwd: root, env, encoding: 'utf8'});
  assert.equal(result.status, 0, result.stderr || result.stdout);
  assert.equal(hash(path.join(gameBin, 'TS3RingBridge.asi')), hash(sourceBridge));
  assert.equal(hash(path.join(gameBin, 'TS3ChatOverlay.asi')), hash(sourceOverlay));
  assert.equal(hash(path.join(gameBin, 'TS3ChatOverlay-strings.txt')), hash(sourceStrings));
  console.log('First installation: bridge, overlay and chat translations verified in a disposable Game/Bin fixture.');
} finally {
  if (fixture.startsWith(tempRoot + path.sep) && path.basename(fixture).startsWith('ts3mp-first-install-'))
    fs.rmSync(fixture, {recursive: true, force: false});
}
