const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {prepare: prepareS3mm} = require('./prepare-s3mm-experiment');
const {prepareLoader} = require('./prepare-asi-loader');
const {computeCompatibility} = require('./network-client');
const {verify: verifyBaseline} = require('../scripts/check-public-baseline');
const {preflight} = require('./setup-preflight');
const {assertGamesClosed} = require('./network-launcher');

const root = path.resolve(__dirname, '..');
const hash = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const sourceHash = file => crypto.createHash('sha256').update(fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n')).digest('hex');

function optionsFrom(args) {
  const options = {prepareOnly: false};
  for (let index = 0; index < args.length; index++) {
    const key = args[index];
    if (key === '--prepare-only') {options.prepareOnly = true; continue;}
    if (!['--game', '--server-url', '--room', '--player-name', '--bind'].includes(key) || !args[index + 1])
      throw Error('Usage: node .\\tools\\setup-multiplayer.js [--game TS3W.exe] [--server-url URL] [--room ID] [--player-name NAME] [--bind IP] [--prepare-only]');
    options[{ '--game': 'game', '--server-url': 'serverUrl', '--room': 'room', '--player-name': 'playerName', '--bind': 'bind' }[key]] = args[++index];
  }
  return options;
}

function findGame(options, existing) {
  if (options.game && (!fs.existsSync(options.game) || !fs.statSync(options.game).isFile()))
    throw Error(`Game executable does not exist: ${options.game}`);
  const candidates = [options.game, process.env.TS3_GAME_EXE, existing?.gameExecutable,
    'C:/Program Files (x86)/Steam/steamapps/common/The Sims 3/Game/Bin/TS3W.exe',
    'C:/Program Files/Steam/steamapps/common/The Sims 3/Game/Bin/TS3W.exe',
    ...['C', 'D', 'E', 'F'].flatMap(drive => [
      `${drive}:/SteamLibrary/steamapps/common/The Sims 3/Game/Bin/TS3W.exe`,
      `${drive}:/Games/SteamLibrary/steamapps/common/The Sims 3/Game/Bin/TS3W.exe`,
      `${drive}:/Program Files/EA Games/The Sims 3/Game/Bin/TS3.exe`,
      `${drive}:/Program Files (x86)/Origin Games/The Sims 3/Game/Bin/TS3W.exe`,
      `${drive}:/Program Files (x86)/Origin Games/The Sims 3/Game/Bin/TS3.exe`,
    ])];
  const game = candidates.find(candidate => candidate && fs.existsSync(candidate) && fs.statSync(candidate).isFile());
  if (!game) throw Error('The Sims 3 executable was not found. Select the executable in Game/Bin to check its version.');
  return path.resolve(game);
}

function stageFile(source, destination, expectedHash, expectedBytes) {
  const fullSource = path.join(root, source), fullDestination = path.join(root, destination);
  if (!fs.existsSync(fullSource) || hash(fullSource) !== expectedHash ||
      (expectedBytes !== undefined && fs.statSync(fullSource).size !== expectedBytes))
    throw Error(`Release manifest mismatch: ${source}`);
  fs.mkdirSync(path.dirname(fullDestination), {recursive: true});
  if (fs.existsSync(fullDestination)) {
    if (hash(fullDestination) !== expectedHash) throw Error(`Existing prepared file differs; preserved: ${fullDestination}`);
  } else fs.copyFileSync(fullSource, fullDestination, fs.constants.COPYFILE_EXCL);
  if (hash(fullDestination) !== expectedHash) throw Error(`Prepared file differs after copy: ${fullDestination}`);
}

function stageRelease() {
  const packageManifest = JSON.parse(fs.readFileSync(path.join(root, 'release/manifest.json'), 'utf8'));
  if (packageManifest.includesNoIntro !== true) throw Error('A release precisa incluir NoIntroMaxis.');
  stageFile(packageManifest.file, 'artifacts/TS3MultiplayerObservation-v35.package', packageManifest.sha256, packageManifest.bytes);
  const native = JSON.parse(fs.readFileSync(path.join(root, 'release/native-manifest.json'), 'utf8'));
  const targets = new Map([
    ['release/TS3RingBridge.asi', 'artifacts/native/TS3RingBridge.asi'],
    ['release/TS3ChatOverlay.asi', 'artifacts/native/TS3ChatOverlay-real.asi'],
    ['release/TS3ChatOverlay-strings.txt', 'artifacts/native/TS3ChatOverlay-strings.txt'],
    ['release/TS3WindowLayout.exe', 'artifacts/native/TS3WindowLayout.exe'],
  ]);
  for (const item of native.files) {
    const destination = targets.get(item.file);
    if (destination) stageFile(item.file, destination, item.sha256, item.bytes);
  }
  if (targets.size !== 4 || [...targets.keys()].some(file => !native.files.some(item => item.file === file)))
    throw Error('Native release manifest is incomplete.');
  const observer = JSON.parse(fs.readFileSync(path.join(root, 'release/interaction-observer-manifest.json'), 'utf8'));
  if (observer.api !== 3 || sourceHash(path.join(root, observer.source)) !== observer.sourceSha256 ||
      hash(path.join(root, observer.file)) !== observer.sha256 || fs.statSync(path.join(root, observer.file)).size !== observer.bytes)
    throw Error('Prebuilt interaction observer manifest mismatch.');
  stageFile(observer.file, 'artifacts/s3mm-interaction-observer/TS3MP.S3MMInteractionObserver.dll', observer.sha256, observer.bytes);
}

function proposedConfig(options, game) {
  const file = path.join(root, 'multiplayer.config.json');
  const config = fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) :
    JSON.parse(fs.readFileSync(path.join(root, 'multiplayer.config.example.json'), 'utf8'));
  config.gameExecutable = game;
  config.server ||= {};
  config.server.worldDirectory ||= 'artifacts/baselines/Sunset Valley.sims3';
  if (options.serverUrl) config.serverUrl = options.serverUrl;
  if (options.room) config.room = options.room;
  if (options.playerName) config.playerName = options.playerName;
  if (options.bind) config.server.bind = options.bind;
  return config;
}

function writeConfig(options, game) {
  const file = path.join(root, 'multiplayer.config.json');
  const existed = fs.existsSync(file);
  const original = existed ? fs.readFileSync(file, 'utf8') : null;
  const config = proposedConfig(options, game);
  const next = JSON.stringify(config, null, 2) + '\n';
  if (original === next) return config;
  if (existed) {
    const backup = path.join(root, 'artifacts/setup-backups', `${Date.now()}-${crypto.randomUUID()}.config.json`);
    fs.mkdirSync(path.dirname(backup), {recursive: true});
    fs.copyFileSync(file, backup, fs.constants.COPYFILE_EXCL);
  }
  const temporary = `${file}.tmp-${crypto.randomUUID()}`;
  fs.writeFileSync(temporary, next, {flag: 'wx'});
  fs.renameSync(temporary, file);
  return config;
}

async function run(options = optionsFrom(process.argv.slice(2))) {
  if (typeof fetch !== 'function' || typeof AbortSignal.timeout !== 'function')
    throw Error('This setup needs Node.js with built-in fetch and AbortSignal.timeout.');
  const configFile = path.join(root, 'multiplayer.config.json');
  const existing = fs.existsSync(configFile) ? JSON.parse(fs.readFileSync(configFile, 'utf8')) : null;
  const game = findGame(options, existing);
  assertGamesClosed();
  preflight(game, proposedConfig(options, game));
  const baseline = verifyBaseline();
  stageRelease();
  await prepareS3mm({fetchRelease: true});
  await prepareLoader(game, {install: false});
  const config = writeConfig(options, game);
  const loader = await prepareLoader(game, {install: !options.prepareOnly});
  if (!options.prepareOnly) await require('./install-prepared-client').run();
  const compatibility = await computeCompatibility(config);
  const compatibilityFile = path.join(root, 'artifacts/server-compatibility.json');
  fs.writeFileSync(compatibilityFile, JSON.stringify(compatibility, null, 2) + '\n');
  console.log(`Included baseline verified: ${baseline.files.length} files, ${baseline.bytes} bytes.`);
  console.log(`ASI loader ${loader.installed ? 'installed' : 'verified or prepared'}: ${loader.target}`);
  console.log(`Setup ${options.prepareOnly ? 'prepared without changing the game installation' : 'installed and verified'}.`);
  console.log(`Server compatibility written to ${compatibilityFile}.`);
  console.log('Next: start the server, then run Start-TS3-Online.cmd on each player PC. Game launch remains a separate step.');
  return {config, baseline, loader, compatibility};
}

if (require.main === module) run().catch(error => {console.error(error.message); process.exitCode = 1;});
module.exports = {run, optionsFrom, findGame, stageRelease, proposedConfig, writeConfig};
