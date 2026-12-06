const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const assert = require('node:assert/strict');
const {EventEmitter} = require('node:events');
const {createRuntimeProfile} = require('./runtime-profile');
const {launchClient, finishRuntimeProfile} = require('./network-launcher');
const {assertProfileAvailable} = require('./network-recovery-client');

async function run() {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-runtime-launcher-'));
  const sourceDocuments = path.join(directory, 'personal/Documents'), gameBin = path.join(directory, 'Game/Bin');
  fs.mkdirSync(gameBin, {recursive: true});
  fs.writeFileSync(path.join(gameBin, 'skuversion.txt'), 'GameVersion = 1.67.2.024037\r\nCode:0.Steam-0.0.32\r\n');
  fs.writeFileSync(path.join(gameBin, 'Default.ini'), '[Version]\r\nlanguages=en-us,fr-fr\r\n');
  const packageSource = path.join(directory, 'known.package'); fs.writeFileSync(packageSource, 'known multiplayer fixture');
  const config = {gameExecutable: path.join(gameBin, 'TS3W.exe'), serverUrl: 'http://127.0.0.1:123', room: 'test', identityDirectory: path.join(directory, 'identities')};
  const previousLocale = process.env.TS3_GAME_LOCALE;
  process.env.TS3_GAME_LOCALE = 'fr-fr';
  const profile = createRuntimeProfile(sourceDocuments, {packageSource, runtimeRoot: path.join(directory, 'runtime')});
  const client = {documents: profile.documents, identityDocuments: sourceDocuments, sessionDirectory: path.join(directory, 'cache'), saveName: 'TS3MP-fixture.sims3',
    serverUrl: config.serverUrl, room: config.room, identity: {slot: 1, playerId: 7, connectionNonce: 8, token: 'fixture', eventPort: 123, chatPort: 124, sessionId: 'fixture', incarnation: 1}};
  let checks = 0, calls = 0;
  const child = new EventEmitter(); child.pid = process.pid;
  const check = (value, message) => {assert.ok(value, message); ++checks;};
  const startProcess = (executable, args, options) => {
    ++calls;
    check(executable === config.gameExecutable && args.includes('-worldFile:"TS3MP-fixture.sims3"'), 'save startup remains intact');
    check(args.includes('-l:fr-fr'), 'game process receives the selected locale');
    check(options.env.TS3_MP_LOCAL_BUILD_DIAGNOSTIC === '1', 'build diagnostic forwards the native F3 opt-in');
    const localized = path.join(profile.documents, 'Electronic Arts', 'Les Sims 3');
    check(fs.realpathSync(localized) === fs.realpathSync(profile.gameDirectory), 'localized game folder resolves to the verified temporary profile');
    check(options.env.TS3_TEST_DOCUMENTS === profile.documents && options.env.TS3_MP_DOCUMENTS === profile.documents,
      'even the first player redirects engine and mod into the clean runtime');
    check(fs.existsSync(path.join(profile.gameDirectory, 'Library', 'TS3MP-open-cas.flag')),
      'a new player without a personal package opens the customized CAS by default');
    process.nextTick(() => child.emit('spawn')); return child;
  };
  try {
    assert.throws(() => launchClient(config, client, {startProcess}), /temporario limpo/); ++checks;
    check(calls === 0, 'a raw personal profile can never spawn a game');
    process.env.TS3_GAME_LOCALE = 'ja-jp';
    assert.throws(() => launchClient(config, client, {runtimeProfile: profile, startProcess}), /not declared/); ++checks;
    process.env.TS3_GAME_LOCALE = 'fr-fr';
    const game = launchClient(config, client, {runtimeProfile: profile, startProcess, buildDiagnostics: true}); await game.started;
    assert.throws(() => assertProfileAvailable(config, sourceDocuments), /instancia aberta/); ++checks;
    check(fs.existsSync(profile.directory), 'the profile survives while its process is running');
    fs.writeFileSync(path.join(profile.gameDirectory, 'TS3MultiplayerObservation.log'), 'diagnostic from this runtime');
    const crashReport = 'xcpt TS3W 26-12-06 15.45.37.txt';
    fs.writeFileSync(path.join(profile.gameDirectory, crashReport), 'native crash fixture');
    fs.writeFileSync(path.join(profile.gameDirectory, 'unrelated.txt'), 'unrelated fixture');
    child.emit('exit', 0); await game.done; await new Promise(resolve => setImmediate(resolve));
    assert.doesNotThrow(() => assertProfileAvailable(config, sourceDocuments)); ++checks;
    const log = finishRuntimeProfile(client, profile, {archiveCrashReports: true});
    check(fs.readFileSync(log, 'utf8') === 'diagnostic from this runtime', 'managed diagnostics survive temporary profile removal');
    check(fs.readFileSync(path.join(path.dirname(log), crashReport), 'utf8') === 'native crash fixture', 'native crash report survives diagnostic profile removal');
    check(!fs.existsSync(path.join(path.dirname(log), 'unrelated.txt')), 'unrelated files stay out of the diagnostics archive');
    check(!fs.existsSync(profile.directory), 'only the runtime is disposed after process exit');
    check(!fs.existsSync(sourceDocuments), 'launcher never creates or modifies the personal Documents tree');
    console.log(`Runtime launcher: ${checks} checks passed; clean-profile requirement, forced redirection, stable locks and diagnostic cleanup; no TS3 started.`);
  } finally {
    if (previousLocale === undefined) delete process.env.TS3_GAME_LOCALE;
    else process.env.TS3_GAME_LOCALE = previousLocale;
    if (fs.existsSync(profile.directory)) profile.dispose();
    const resolved = path.resolve(directory);
    if (path.dirname(resolved) !== path.resolve(os.tmpdir()) || !path.basename(resolved).startsWith('ts3-runtime-launcher-')) throw Error('Unsafe fixture cleanup.');
    fs.rmSync(resolved, {recursive: true, force: true});
  }
}
run().catch(error => {console.error(error.stack); process.exitCode = 1;});
