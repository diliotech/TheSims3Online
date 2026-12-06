const fs = require('node:fs');
const path = require('node:path');
const {execFileSync} = require('node:child_process');

const root = path.resolve(__dirname, '..');
const candidates = execFileSync('git', ['ls-files', '--cached', '--others', '--exclude-standard', '-z'], {cwd: root})
  .toString('utf8').split('\0').filter(Boolean).filter(relative => fs.existsSync(path.join(root, relative)));
const problems = [];
let approvedBaseline = new Set();
try {
  const manifest = require('./check-public-baseline').verify();
  approvedBaseline = new Set(manifest.files.map(file => `artifacts/baselines/${manifest.save}/${file.path}`));
  for (const file of [...approvedBaseline, 'artifacts/baselines/Sunset Valley.manifest.json'])
    if (!candidates.includes(file)) problems.push(`${file}: published baseline file not in Git candidates`);
} catch (error) { problems.push(`Published baseline: ${error.message}`); }
const forbidden = /\.(?:asi|dll|exe|package|nhd|s3sa|obj|pdb|log|mdmp|dmp|bak|wire|zip|7z|pem|pfx|key)$/i;
const approvedPackage = 'release/TS3MultiplayerObservation-v35.package';
const approvedNative = new Set(['release/TS3RingBridge.asi', 'release/TS3ChatOverlay.asi', 'release/TS3WindowLayout.exe']);
const approvedObserver = 'release/TS3MP.S3MMInteractionObserver.dll';
const approvedLoadingFiles = new Set(['assets/loading-screen.png',
  'release/TS3MultiplayerLoadingScreen.package', 'release/TS3MultiplayerLoadingText.package',
  'release/TS3MultiplayerLoadingMusic.package']);
const approvedLauncherFiles = new Set(['release/TheSims3OnlineLauncher.exe',
  'assets/launcher/logo.png', 'assets/launcher/background.png',
  'assets/launcher/icon.png', 'assets/launcher/icon.ico',
  'launcher/ui/index.html', 'launcher/ui/style.css', 'launcher/ui/app.js', 'launcher/strings.txt',
  'release/Microsoft.Web.WebView2.Core.dll', 'release/Microsoft.Web.WebView2.WinForms.dll',
  'release/runtimes/win-x86/native/WebView2Loader.dll', 'release/runtimes/win-x64/native/WebView2Loader.dll',
  'release/runtimes/win-arm64/native/WebView2Loader.dll',
  'release/WebView2-LICENSE.txt', 'release/WebView2-NOTICE.txt']);
for (const relative of candidates) {
  const file = path.join(root, relative);
  const stat = fs.statSync(file);
  const name = relative.replaceAll('\\', '/');
  if (forbidden.test(relative) && name !== approvedPackage && name !== 'probe/resources/NoIntroMaxis.package' && !approvedNative.has(name) &&
      name !== approvedObserver && !approvedBaseline.has(name) && !approvedLoadingFiles.has(name) &&
      !approvedLauncherFiles.has(name))
    problems.push(`${relative}: binary, generated or private extension`);
  if (stat.size > 1024 * 1024 && name !== 'release/TS3ChatOverlay.asi' &&
      !approvedBaseline.has(name) && !approvedLoadingFiles.has(name) && !approvedLauncherFiles.has(name))
    problems.push(`${relative}: larger than 1 MiB`);
  if (approvedBaseline.has(name) && stat.size > 50 * 1024 * 1024)
    problems.push(`${relative}: baseline file exceeds the 50 MiB warning threshold`);
  if (name === 'release/WebView2-LICENSE.txt' || name === 'release/WebView2-NOTICE.txt') continue;
  if (!/\.(?:md|js|json|cs|cpp|c|h|xml|cmd|ps1|txt|java|csproj|cmake)$/i.test(relative) &&
      !['.gitignore', '.gitattributes', 'CMakeLists.txt'].includes(path.basename(relative))) continue;
  const content = fs.readFileSync(file, 'utf8');
  const lines = content.split(/\r?\n/);
  for (let index = 0; index < lines.length; index++) {
    if (/[\t ]+$/.test(lines[index])) problems.push(`${relative}:${index + 1}: trailing whitespace`);
  }
}
for (const relative of candidates.filter(file => file.toLowerCase().endsWith('.md'))) {
  const content = fs.readFileSync(path.join(root, relative), 'utf8');
  for (const match of content.matchAll(/\[[^\]]+\]\(([^)]+)\)/g)) {
    const target = decodeURIComponent(match[1].split('#')[0]);
    if (!target || /^(?:https?:|mailto:)/i.test(target)) continue;
    const destination = path.resolve(root, path.dirname(relative), target);
    if (destination.startsWith(path.join(root, 'artifacts') + path.sep)) continue;
    if (!fs.existsSync(destination))
      problems.push(`${relative}: broken link ${target}`);
  }
}
JSON.parse(fs.readFileSync(path.join(root, 'multiplayer.config.example.json'), 'utf8'));
let origin = '';
try { origin = execFileSync('git', ['remote', 'get-url', 'origin'], {cwd: root, stdio: ['ignore', 'pipe', 'ignore']}).toString('utf8').trim(); }
catch { /* No remote in the unpublished preparation tree. */ }
if (origin) {
  const expectedCloneUrl = /^git@github\.com:(.+)$/.test(origin)
    ? `https://github.com/${origin.slice('git@github.com:'.length)}` : origin;
  if (!fs.readFileSync(path.join(root, 'README.md'), 'utf8').includes(`git clone ${expectedCloneUrl}`))
    problems.push('README.md: the clone command does not match the origin remote');
}
if (candidates.includes(approvedPackage)) {
  const crypto = require('node:crypto');
  const manifest = JSON.parse(fs.readFileSync(path.join(root, 'release/manifest.json'), 'utf8'));
  const bytes = fs.readFileSync(path.join(root, approvedPackage));
  if (manifest.includesNoIntro !== true) problems.push('Release must include NoIntroMaxis');
  try {require('../tools/embed-nointro').verifyEmbeddedNoIntro(path.join(root, approvedPackage));}
  catch (error) {problems.push(error.message);}
  const sha256 = crypto.createHash('sha256').update(bytes).digest('hex');
  if (manifest.sha256 !== sha256 || manifest.bytes !== bytes.length)
    problems.push(`${approvedPackage}: manifest hash or size mismatch`);
}
if (candidates.includes(approvedObserver)) {
  const crypto = require('node:crypto');
  const manifest = JSON.parse(fs.readFileSync(path.join(root, 'release/interaction-observer-manifest.json'), 'utf8'));
  for (const [file, expected] of [[manifest.file, manifest.sha256], [manifest.source, manifest.sourceSha256]]) {
    const bytes = file === manifest.source ? fs.readFileSync(path.join(root, file), 'utf8').replace(/\r\n/g, '\n') : fs.readFileSync(path.join(root, file));
    const actual = crypto.createHash('sha256').update(bytes).digest('hex');
    if (actual !== expected) problems.push(`${file}: observer manifest hash mismatch`);
  }
  if (fs.statSync(path.join(root, manifest.file)).size !== manifest.bytes) problems.push(`${manifest.file}: observer size mismatch`);
}
const loadingManifestPath = path.join(root, 'release/loading-assets-manifest.json');
if (!fs.existsSync(loadingManifestPath)) problems.push('release/loading-assets-manifest.json: missing');
else {
  const crypto = require('node:crypto');
  const manifest = JSON.parse(fs.readFileSync(loadingManifestPath, 'utf8'));
  const listed = new Set(manifest.files.map(entry => entry.file));
  if (listed.size !== approvedLoadingFiles.size || [...approvedLoadingFiles].some(file => !listed.has(file)))
    problems.push('release/loading-assets-manifest.json: unexpected file list');
  for (const entry of manifest.files) {
    if (!candidates.includes(entry.file)) problems.push(`${entry.file}: loading asset not in Git candidates`);
    const file = path.join(root, entry.file);
    if (!fs.existsSync(file)) { problems.push(`${entry.file}: missing loading asset`); continue; }
    const bytes = fs.readFileSync(file);
    if (bytes.length !== entry.bytes || crypto.createHash('sha256').update(bytes).digest('hex') !== entry.sha256)
      problems.push(`${entry.file}: loading asset hash or size mismatch`);
  }
}
const nativeManifestPath = path.join(root, 'release/native-manifest.json');
if (fs.existsSync(nativeManifestPath)) {
  const crypto = require('node:crypto');
  const manifest = JSON.parse(fs.readFileSync(nativeManifestPath, 'utf8'));
  const expectedFiles = new Set([...approvedNative, 'release/TS3ChatOverlay-strings.txt',
    'release/IMGUI-LICENSE.txt', 'release/MINHOOK-LICENSE.txt']);
  for (const entry of manifest.files) {
    if (!candidates.includes(entry.file)) problems.push(`${entry.file}: native release file not in Git candidates`);
    const file = path.join(root, entry.file);
    if (!fs.existsSync(file)) {problems.push(`${entry.file}: missing native release file`); continue;}
    const bytes = fs.readFileSync(file);
    if (bytes.length !== entry.bytes || crypto.createHash('sha256').update(bytes).digest('hex') !== entry.sha256)
      problems.push(`${entry.file}: native manifest hash or size mismatch`);
  }
  if (manifest.files.length !== expectedFiles.size ||
      manifest.files.some(entry => !expectedFiles.delete(entry.file)))
    problems.push('release/native-manifest.json: expected three binaries, the chat catalog and two notices');
}
const launcherManifestPath = path.join(root, 'release/launcher-manifest.json');
if (!fs.existsSync(launcherManifestPath)) problems.push('release/launcher-manifest.json: missing');
else {
  const crypto = require('node:crypto');
  const manifest = JSON.parse(fs.readFileSync(launcherManifestPath, 'utf8'));
  const listed = new Set(manifest.files.map(entry => entry.file));
  if (listed.size !== approvedLauncherFiles.size || [...approvedLauncherFiles].some(file => !listed.has(file)))
    problems.push('release/launcher-manifest.json: unexpected file list');
  for (const entry of manifest.files) {
    if (!candidates.includes(entry.file)) problems.push(`${entry.file}: launcher file not in Git candidates`);
    const file = path.join(root, entry.file);
    if (!fs.existsSync(file)) {problems.push(`${entry.file}: missing launcher file`); continue;}
    const bytes = fs.readFileSync(file);
    if (bytes.length !== entry.bytes || crypto.createHash('sha256').update(bytes).digest('hex') !== entry.sha256)
      problems.push(`${entry.file}: launcher manifest hash or size mismatch`);
  }
}
console.log(`Git candidates: ${candidates.length}; ${candidates.reduce((sum, item) => sum + fs.statSync(path.join(root, item)).size, 0)} bytes.`);
if (problems.length) {
  for (const problem of problems) console.error(problem);
  process.exitCode = 1;
} else console.log('No forbidden candidate files, oversized files, trailing whitespace or broken entry-guide links.');
