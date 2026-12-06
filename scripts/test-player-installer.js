const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const {execFileSync, spawnSync} = require('node:child_process');
const {setTimeout: delay} = require('node:timers/promises');
const root = path.resolve(__dirname, '..');
const source = path.join(root, 'artifacts/player-installer/TheSims3OnlineSetup.exe');

async function waitForInstaller(pid) {
  const deadline = Date.now() + 150000;
  while (Date.now() < deadline) {
    try { process.kill(pid, 0); }
    catch (error) { if (error.code === 'ESRCH') return; throw error; }
    await delay(300);
  }
  throw Error('The test installer did not exit. Inspect the fixture before retrying.');
}

async function test() {
  // Inno writes per-user uninstall information. Preserve existing installations.
  const key = 'HKCU\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\TheSims3Online.Player_is1';
  for (const arch of ['32', '64']) {
    const result = spawnSync('reg.exe', ['query', key, '/reg:' + arch], {windowsHide: true});
    if (result.status !== 1) throw Error('Installer test requires a clean per-user registration.');
  }
  const fixture = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-installer-smoke-'));
  const destination = path.join(fixture, 'installed');
  const downloadDirectory = path.join(fixture, 'downloads');
  const localAppData = path.join(fixture, 'LocalAppData');
  for (const dir of [destination, downloadDirectory, localAppData]) fs.mkdirSync(dir);
  const options = {cwd: fixture, windowsHide: true, encoding: 'utf8', timeout: 150000};
  const installArgs = ['/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS', '/DIR=' + destination];
  const uninstall = path.join(destination, 'unins000.exe');
  let installerExited = true;
  try {
    execFileSync(source, installArgs, options);
    const bundledNode = path.join(destination, 'runtime/node.exe');
    const launcher = path.join(destination, 'release/TheSims3OnlineLauncher.exe');
    execFileSync(launcher, ['--self-test', 'pt-BR'], options);
    execFileSync(bundledNode, [path.join(destination, 'scripts/check-public-baseline.js')], options);
    const modFile = 'release/TS3MultiplayerObservation-v35.package';
    assert.deepEqual(fs.readFileSync(path.join(destination, modFile)), fs.readFileSync(path.join(root, modFile)));

    const room = path.join(destination, 'artifacts/launcher-rooms/smoke');
    fs.mkdirSync(room, {recursive: true});
    const saved = path.join(room, 'active-room.json');
    fs.writeFileSync(saved, '{"room":"smoke"}');
    const identity = path.join(fixture, 'Documents');
    const modelRoot = path.join(localAppData, 'TS3Multiplayer/saved-sims');
    const personal = require(path.join(destination, 'tools/personal-sim-template'));
    const model = require('../tools/tests/player-package-fixture')();
    personal.store(identity, model, modelRoot);
    // A player can upgrade with a pre-generation CAS package from an older install.
    const legacyIdentity = path.join(fixture, 'LegacyDocuments');
    const legacy = personal.paths(legacyIdentity, modelRoot);
    const legacyKey = crypto.randomBytes(32);
    fs.writeFileSync(legacy.packageFile, model, {flag: 'wx'});
    fs.writeFileSync(legacy.keyFile, legacyKey, {flag: 'wx'});
    fs.writeFileSync(legacy.sealFile, JSON.stringify({version: 1, hmac: crypto.createHmac('sha256', legacyKey).update(model).digest('hex')}), {flag: 'wx'});

    const versionFile = path.join(destination, 'launcher/player-version.txt');
    const version = fs.readFileSync(versionFile, 'utf8').trim();
    assert.notEqual(version, '0.0.0');
    // Simulate the previous release only in this disposable install.
    fs.writeFileSync(versionFile, '0.0.0\n');
    const tag = 'v' + version, name = path.basename(source);
    const digest = 'sha256:' + crypto.createHash('sha256').update(fs.readFileSync(source)).digest('hex');
    const receipt = path.join(fixture, 'spawn.json');
    const log = path.join(fixture, 'update-install.log');
    const spec = path.join(fixture, 'transport.json');
    fs.writeFileSync(spec, JSON.stringify({source, receipt, downloadDirectory, installArgs: [...installArgs, '/LOG=' + log],
      release: {tag_name: tag, assets: [{name, size: fs.statSync(source).size, digest,
        browser_download_url: `https://github.com/diliotech/TheSims3Online/releases/download/${tag}/${name}`}]}}));
    const updater = path.join(destination, 'tools/launcher-update.js');
    const preload = path.join(root, 'tools/tests/local-update-transport.cjs');
    const result = spawnSync(bundledNode, ['--require', preload, updater], {...options, env: {
      ...process.env, LOCALAPPDATA: localAppData, TEMP: downloadDirectory, TMP: downloadDirectory, TS3_UPDATE_TEST_SPEC: spec,
    }});
    if (result.error) throw result.error;
    assert.equal(result.status, 10, result.stderr || 'launcher must receive its installer-started exit code');
    const launched = JSON.parse(fs.readFileSync(receipt));
    assert.equal(launched.digest, digest);
    assert.ok(Number.isInteger(launched.pid) && launched.pid > 0);
    installerExited = false;
    await waitForInstaller(launched.pid);
    installerExited = true;
    const logBytes = fs.readFileSync(log);
    const logText = logBytes.toString(logBytes.includes(0) ? 'utf16le' : 'utf8');
    assert.match(logText, /Installation process succeeded/i);
    assert.equal(fs.readFileSync(versionFile, 'utf8').trim(), version);
    assert.equal(fs.readFileSync(saved, 'utf8'), '{"room":"smoke"}');
    const modelModule = require.resolve(path.join(destination, 'tools/personal-sim-template'));
    assert.deepEqual(fs.readFileSync(modelModule), fs.readFileSync(path.join(root, 'tools/personal-sim-template.js')));
    assert.deepEqual(fs.readFileSync(launcher), fs.readFileSync(path.join(root, 'release/TheSims3OnlineLauncher.exe')));
    delete require.cache[modelModule];
    const upgraded = require(modelModule);
    assert.deepEqual(upgraded.read(identity, modelRoot), model);
    assert.deepEqual(upgraded.read(legacyIdentity, modelRoot), model);
    execFileSync(launcher, ['--self-test', 'pt-BR'], options);
    console.log(`Player installer: installed, updated from simulated 0.0.0 to ${version} through the installed updater, verified real installer download, exit 10, room, legacy and current sealed CAS models.`);
  } finally {
    if (installerExited) {
      if (fs.existsSync(uninstall)) execFileSync(uninstall, ['/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'], options);
      if (path.dirname(fixture) !== path.resolve(os.tmpdir()) || !path.basename(fixture).startsWith('ts3-installer-smoke-')) throw Error('Unexpected fixture path.');
      fs.rmSync(fixture, {recursive: true, force: true, maxRetries: 5, retryDelay: 500});
    } else console.error('Installer still running. Fixture retained at ' + fixture);
  }
}
test().catch(error => {console.error(error); process.exitCode = 1;});
