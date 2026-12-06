const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { execFileSync } = require('node:child_process');
const root = path.resolve(__dirname, '..');
const source = path.join(root, 'artifacts/TS3MultiplayerObservation-v35.package');
const bridgeSource = path.join(root, 'artifacts/native/TS3RingBridge.asi');
const gameBin = path.dirname(process.env.TS3_GAME_EXE || 'C:/Program Files (x86)/Steam/steamapps/common/The Sims 3/Game/Bin/TS3W.exe');
const bridgeTarget = path.join(gameBin, 'TS3RingBridge.asi');
const overlaySource = process.env.TS3_MP_OVERLAY_SOURCE || path.join(root, 'artifacts/native/TS3ChatOverlay-real.asi');
const overlayTarget = path.join(gameBin, 'TS3ChatOverlay.asi');
const stringsSource = path.join(root, 'artifacts/native/TS3ChatOverlay-strings.txt');
const stringsTarget = path.join(gameBin, 'TS3ChatOverlay-strings.txt');
const running = execFileSync('tasklist.exe', ['/FI', 'IMAGENAME eq TS3W.exe', '/FO', 'CSV', '/NH'], { encoding: 'utf8' });
if (/"TS3W\.exe"/i.test(running)) throw Error('Feche o TS3W antes de trocar o pacote.');
const hash = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const expected = hash(source);
const bridgeExpected = hash(bridgeSource);
const overlayExpected = hash(overlaySource);
const stringsExpected = hash(stringsSource);
const backup = path.join(root, 'artifacts/player-spawn-backups', Date.now() + '-' + crypto.randomUUID());
fs.mkdirSync(backup, { recursive: true });
const profiles = process.env.TS3_MP_INSTALL_PROFILES ? JSON.parse(process.env.TS3_MP_INSTALL_PROFILES).map(documents => path.join(path.resolve(documents), 'Electronic Arts/The Sims 3')) : [
  path.join(process.env.USERPROFILE, 'Documents/Electronic Arts/The Sims 3'),
  path.join(root, 'artifacts/second-game/Documents/Electronic Arts/The Sims 3'),
];
const plan = profiles.map((profile, index) => {
  const target = path.join(profile, 'Mods/Packages/TS3MultiplayerObservation.package');
  if (!fs.existsSync(target)) throw Error(`Pacote atual ausente: ${target}`);
  return { profile, target, cache: path.join(profile, 'scriptCache.package'),
    packageBackup: path.join(backup, `profile-${index}.package`),
    cacheBackup: path.join(backup, `profile-${index}-scriptCache.package`), before: hash(target) };
});
const bridge = {source: bridgeSource, target: bridgeTarget, before: fs.existsSync(bridgeTarget) ? hash(bridgeTarget) : null,
  expected: bridgeExpected, backup: path.join(backup, 'TS3RingBridge.asi')};
const overlay = {source: overlaySource, target: overlayTarget, before: fs.existsSync(overlayTarget) ? hash(overlayTarget) : null,
  expected: overlayExpected, backup: path.join(backup, 'TS3ChatOverlay.asi')};
const strings = {source: stringsSource, target: stringsTarget, before: fs.existsSync(stringsTarget) ? hash(stringsTarget) : null,
  expected: stringsExpected, backup: path.join(backup, 'TS3ChatOverlay-strings.txt')};
fs.writeFileSync(path.join(backup, 'manifest.json'), JSON.stringify({ source, expected, plan, bridge, overlay, strings }, null, 2) + '\n');
for (const item of plan) fs.copyFileSync(item.target, item.packageBackup, fs.constants.COPYFILE_EXCL);
if (bridge.before) fs.copyFileSync(bridgeTarget, bridge.backup, fs.constants.COPYFILE_EXCL);
if (overlay.before) fs.copyFileSync(overlayTarget, overlay.backup, fs.constants.COPYFILE_EXCL);
if (strings.before) fs.copyFileSync(stringsTarget, strings.backup, fs.constants.COPYFILE_EXCL);
try {
  if ((fs.existsSync(bridgeTarget) ? hash(bridgeTarget) : null) !== bridge.before) throw Error('Ponte nativa alterada durante instalacao.');
  fs.copyFileSync(bridgeSource, bridgeTarget, bridge.before ? 0 : fs.constants.COPYFILE_EXCL);
  if (hash(bridgeTarget) !== bridgeExpected) throw Error('Hash da ponte nativa divergiu.');
  if ((fs.existsSync(overlayTarget) ? hash(overlayTarget) : null) !== overlay.before) throw Error('Overlay alterado durante instalacao.');
  fs.copyFileSync(overlaySource, overlayTarget, overlay.before ? 0 : fs.constants.COPYFILE_EXCL);
  if (hash(overlayTarget) !== overlayExpected) throw Error('Hash do overlay divergiu.');
  if ((fs.existsSync(stringsTarget) ? hash(stringsTarget) : null) !== strings.before) throw Error('Traducoes do chat alteradas durante instalacao.');
  fs.copyFileSync(stringsSource, stringsTarget, strings.before ? 0 : fs.constants.COPYFILE_EXCL);
  if (hash(stringsTarget) !== stringsExpected) throw Error('Hash das traducoes do chat divergiu.');
  for (const item of plan) {
    if (hash(item.target) !== item.before) throw Error(`Pacote alterado durante instalacao: ${item.target}`);
    if (fs.existsSync(item.cache)) fs.renameSync(item.cache, item.cacheBackup);
    fs.copyFileSync(source, item.target);
    if (hash(item.target) !== expected) throw Error(`Hash divergente: ${item.target}`);
    fs.mkdirSync(path.join(item.profile, 'Library'), { recursive: true });
  }
} catch (error) {
  if (bridge.before) fs.copyFileSync(bridge.backup, bridgeTarget);
  else if (fs.existsSync(bridgeTarget) && hash(bridgeTarget) === bridgeExpected) fs.unlinkSync(bridgeTarget);
  if (overlay.before) fs.copyFileSync(overlay.backup, overlayTarget);
  else if (fs.existsSync(overlayTarget) && hash(overlayTarget) === overlayExpected) fs.unlinkSync(overlayTarget);
  if (strings.before) fs.copyFileSync(strings.backup, stringsTarget);
  else if (fs.existsSync(stringsTarget) && hash(stringsTarget) === stringsExpected) fs.unlinkSync(stringsTarget);
  for (const item of plan) {
    fs.copyFileSync(item.packageBackup, item.target);
    if (fs.existsSync(item.cacheBackup)) {
      if (fs.existsSync(item.cache)) fs.renameSync(item.cache, item.cache + '.failed-' + Date.now());
      fs.copyFileSync(item.cacheBackup, item.cache);
    }
  }
  throw error;
}
console.log(JSON.stringify({ installed: profiles, sha256: expected, bridgeSha256: bridgeExpected,
  overlaySha256: overlayExpected, chatStringsSha256: stringsExpected, backup }, null, 2));
