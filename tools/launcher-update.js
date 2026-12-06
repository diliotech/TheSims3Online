const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');
const {Readable, Transform} = require('node:stream');
const {pipeline} = require('node:stream/promises');
const {spawn} = require('node:child_process');
const repo = 'diliotech/TheSims3Online';
const installer = 'TheSims3OnlineSetup.exe';

function version(value) {
  const match = /^v?(\d{1,5})\.(\d{1,5})\.(\d{1,5})$/.exec(value);
  if (!match) throw Error('Invalid player release version.');
  return match.slice(1).map(Number);
}
function updateAsset(release, installed) {
  if (release.draft || release.prerelease) return null;
  const local = version(installed), remote = version(release.tag_name);
  const change = remote.findIndex((part, i) => part !== local[i]);
  if (change === -1 || remote[change] < local[change]) return null;
  const item = release.assets.find(asset => asset.name === installer);
  if (!item || !/^sha256:[0-9a-f]{64}$/.test(item.digest) || !Number.isSafeInteger(item.size) ||
      item.size <= 0 || item.size > 256 * 1024 * 1024 ||
      item.browser_download_url !== `https://github.com/${repo}/releases/download/${release.tag_name}/${installer}`)
    throw Error('Release has no verified player installer.');
  return item;
}
async function downloadInstaller(asset, directory, download = fetch) {
  const response = await download(asset.browser_download_url, {signal: AbortSignal.timeout(180000)});
  if (!response.ok) throw Error('Installer download failed: HTTP ' + response.status);
  const hash = crypto.createHash('sha256');
  let size = 0;
  const target = path.join(directory, installer);
  await pipeline(Readable.fromWeb(response.body), new Transform({transform(chunk, encoding, done) {
    size += chunk.length;
    if (size > asset.size) return done(Error('Release size exceeded.'));
    hash.update(chunk); done(null, chunk);
  }}), fs.createWriteStream(target, {flags: 'wx'}));
  if (size !== asset.size || 'sha256:' + hash.digest('hex') !== asset.digest) throw Error('Installer integrity check failed.');
  return target;
}
async function run() {
  const response = await fetch(`https://api.github.com/repos/${repo}/releases/latest`, {signal: AbortSignal.timeout(15000)});
  if (response.status === 404) return;
  if (!response.ok) throw Error('GitHub Releases: HTTP ' + response.status);
  const asset = updateAsset(await response.json(), fs.readFileSync(path.join(__dirname, '../launcher/player-version.txt'), 'utf8').trim());
  if (!asset) return;
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'TS3OnlineUpdate-'));
  try {
    const target = await downloadInstaller(asset, directory);
    const child = spawn(target, [], {detached: true, stdio: 'ignore'});
    await new Promise((resolve, reject) => {child.once('spawn', resolve); child.once('error', reject);});
    child.unref(); process.exitCode = 10;
  } catch (error) {
    fs.rmSync(path.join(directory, installer), {force: true}); fs.rmdirSync(directory); throw error;
  }
}
if (require.main === module) run().catch(error => {console.error(error.message); process.exitCode = 1;});
module.exports = {updateAsset, downloadInstaller};
