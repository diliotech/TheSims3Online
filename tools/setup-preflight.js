const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const {assertSupportedGameVersion} = require('./game-version-policy');
const {loaderSha256} = require('./prepare-asi-loader');

const root = path.resolve(__dirname, '..');
const hash = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const gameHashes = {
  'TS3W.exe': require('./game-version-policy').testedExecutableSha256,
  'simcore.package': 'cfec4dc8bf90a67a89437e3871bf20f1146330358a39b4a4f8e41f9b045d8575',
  'scripts.package': '0b6c3cd5ef22ad03df1f33065bcbd4e20bd7f4f29d0a96b6b868f5588b7d0c87',
  'gameplay.package': '9c68db66d62816128b5281ea5dd09e65bb2d0ae4e45db37bf024bb69cbf1d4f0',
};

function assertFile(file, expected, label) {
  if (!fs.existsSync(file) || !fs.statSync(file).isFile() || hash(file) !== expected)
    throw Error(`${label} absent or different from the tested build; preserved: ${file}`);
}

function assertAbsentOrMatching(file, expected, label) {
  if (fs.existsSync(file)) assertFile(file, expected, label);
}

function preflight(game, config, {base = root, expectedGameHashes = gameHashes,
  checkVersion = assertSupportedGameVersion} = {}) {
  checkVersion(game);
  const bin = path.dirname(game);
  for (const [name, expected] of Object.entries(expectedGameHashes))
    assertFile(path.join(bin, name), expected, `Game ${name}`);

  const native = JSON.parse(fs.readFileSync(path.join(base, 'release/native-manifest.json'), 'utf8'));
  const expectedNative = name => {
    const entry = native.files.find(file => file.file === `release/${name}`);
    if (!entry) throw Error(`Native release manifest is missing ${name}.`);
    return entry.sha256;
  };
  assertAbsentOrMatching(path.join(bin, 'wininet.dll'), loaderSha256, 'ASI loader');
  assertAbsentOrMatching(path.join(bin, 'TS3RingBridge.asi'), expectedNative('TS3RingBridge.asi'), 'Bridge');
  assertAbsentOrMatching(path.join(bin, 'TS3ChatOverlay.asi'), expectedNative('TS3ChatOverlay.asi'), 'Chat overlay');
  assertAbsentOrMatching(path.join(bin, 'TS3ChatOverlay-strings.txt'), expectedNative('TS3ChatOverlay-strings.txt'), 'Chat translations');

  const observer = JSON.parse(fs.readFileSync(path.join(base, 'release/interaction-observer-manifest.json'), 'utf8'));
  const s3mm = path.join(bin, 'Sims3MonoModder.asi');
  const documents = path.resolve(config.documents || path.join(process.env.USERPROFILE || os.homedir(), 'Documents'));
  const mods = path.join(documents, 'Electronic Arts/The Sims 3/S3MM/Mods');
  const observerTarget = path.join(mods, 'TS3MP.S3MMInteractionObserver.dll');
  const receipt = path.join(base, 'artifacts/s3mm-interaction-observer/installation.json');
  const expectedS3mm = require('./prepare-s3mm-experiment').releaseSha256;
  if (fs.existsSync(receipt)) {
    const record = JSON.parse(fs.readFileSync(receipt, 'utf8'));
    if (record.version !== 1 || !['installed', 'removed'].includes(record.status) || !Array.isArray(record.files) ||
        record.files.length !== 2 || record.files[0].target !== s3mm ||
        record.files[1].target !== observerTarget || record.files[0].sha256 !== expectedS3mm ||
        record.files[1].sha256 !== observer.sha256)
      throw Error(`Existing S3MM installation receipt needs inspection; preserved: ${receipt}`);
    if (record.status === 'installed') {
      assertFile(s3mm, expectedS3mm, 'S3MM');
      assertFile(observerTarget, observer.sha256, 'Interaction observer');
      if (fs.readdirSync(mods).some(name => name !== path.basename(observerTarget)))
        throw Error(`S3MM Mods contains another file; preserved: ${mods}`);
    } else if (fs.existsSync(s3mm) || fs.existsSync(observerTarget) ||
        (fs.existsSync(mods) && fs.readdirSync(mods).length))
      throw Error(`Removed S3MM installation still has files; preserved: ${s3mm} / ${mods}`);
  } else {
    if (fs.existsSync(s3mm) || fs.existsSync(observerTarget) ||
        (fs.existsSync(mods) && fs.readdirSync(mods).length))
      throw Error(`Existing S3MM files have no setup receipt; preserved: ${s3mm} / ${mods}`);
  }
  return {game, documents};
}

module.exports = {preflight, gameHashes};
