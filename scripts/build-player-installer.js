const fs = require('node:fs');
const path = require('node:path');
const {execFileSync} = require('node:child_process');
const {verifyEmbeddedNoIntro} = require('../tools/embed-nointro');
const root = path.resolve(__dirname, '..');
const output = path.join(root, 'artifacts/player-installer');
const release = path.join(root, 'release');
const version = fs.readFileSync(path.join(root, 'launcher/player-version.txt'), 'utf8').trim();
const files = new Map();

function add(source, dest = source) {
  const file = path.resolve(root, source);
  if (!fs.statSync(file).isFile()) throw Error('Missing installer input: ' + source);
  files.set(dest.replaceAll('\\', '/'), file);
}
function dependencies(file) {
  const relative = path.relative(root, file).replaceAll('\\', '/');
  if (files.has(relative)) return;
  add(relative);
  const source = fs.readFileSync(file, 'utf8');
  for (const match of source.matchAll(/require(?:\.resolve)?\(['"](\.{1,2}\/[^'"]+)['"]\)/g))
    dependencies(require.resolve(path.resolve(path.dirname(file), match[1])));
}
function manifest(name) {
  const manifestFile = 'release/' + name;
  add(manifestFile);
  const record = JSON.parse(fs.readFileSync(path.join(root, manifestFile)));
  for (const entry of record.files || [record]) {
    add(entry.file);
    const bytes = fs.readFileSync(path.join(root, entry.file));
    if (require('node:crypto').createHash('sha256').update(bytes).digest('hex') !== entry.sha256)
      throw Error('Release hash mismatch: ' + entry.file);
  }
}
async function build() {
  if (process.platform !== 'win32' || process.arch !== 'x64') throw Error('Build with x64 Node.js on Windows.');
  fs.mkdirSync(output, {recursive: true});
  const compiler = process.env.ISCC_EXE || path.join(root, 'artifacts/inno-player-build/ISCC.exe');
  const license = path.join(output, 'Node-LICENSE.txt');
  const response = await fetch('https://raw.githubusercontent.com/nodejs/node/' + process.version + '/LICENSE', {signal: AbortSignal.timeout(30000)});
  if (!response.ok) throw Error('Could not retrieve the Node license for ' + process.version);
  fs.writeFileSync(license, await response.text());
  add(process.execPath, 'runtime/node.exe'); add(license, 'runtime/LICENSE.txt');
  verifyEmbeddedNoIntro(path.join(release, 'TS3MultiplayerObservation-v35.package'));
  for (const name of ['manifest.json', 'native-manifest.json', 'interaction-observer-manifest.json', 'loading-assets-manifest.json', 'launcher-manifest.json']) manifest(name);
  const baseline = require('./check-public-baseline').verify();
  add('artifacts/baselines/Sunset Valley.manifest.json');
  for (const file of baseline.files) add('artifacts/baselines/' + baseline.save + '/' + file.path);
  for (const file of ['multiplayer.config.example.json', 'launcher/player-version.txt', 'probe/S3MMInteractionObserver.cs']) add(file);
  // Scripts started as child processes have no static require edge.
  for (const module of ['check-launcher-game','setup-multiplayer','direct-link-session','public-room-directory','test-two-games-local-isolated',
    'install-player-spawn','start-network-game','launcher-update']) dependencies(require.resolve('../tools/' + module));
  add('release/TS3MultiplayerObservation-v35.package', 'artifacts/TS3MultiplayerObservation-v35.package');
  const list = path.join(output, 'files.iss');
  fs.writeFileSync(list, '\ufeff' + [...files].map(([dest, source]) => {
    const dir = path.win32.dirname(dest), file = path.win32.basename(dest);
    return `Source: "${source}"; DestDir: "{app}${dir === '.' ? '' : '\\' + dir.replaceAll('/', '\\')}"; DestName: "${file}"; Flags: ignoreversion`;
  }).join('\r\n'));
  execFileSync(compiler, ['/Q', '/DPlayerVersion=' + version,
    path.join(root, 'launcher/player-setup.iss')], {cwd: root, stdio: 'inherit'});
  console.log(path.join(output, 'TheSims3OnlineSetup.exe'));
}
build().catch(error => {console.error(error.message); process.exitCode = 1;});
