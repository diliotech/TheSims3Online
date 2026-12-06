const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const {readGameVersion, assertSupportedGameVersion} = require('./game-version-policy');

const parent = path.resolve(os.tmpdir());
const directory = fs.mkdtempSync(path.join(parent, 'ts3-game-version-'));
const executable = path.join(directory, 'TS3W.exe'), sku = path.join(directory, 'skuversion.txt');
let checks = 0;
const expect = (actual, expected) => {assert.deepEqual(actual, expected); ++checks;};
const refused = (callback, reason) => {assert.throws(callback, reason); ++checks;};
const write = (version = '1.67.2.024037', code = '0.Steam-0.0.32') => fs.writeFileSync(sku,
  `GameVersion = ${version} \r\nCode:${code} \r\nAsset:1.Content.rl.41 \r\nThumbnails:1.Thumbnail.dl.933\r\n`);
try {
  refused(() => readGameVersion(executable), /Nao foi possivel verificar/);
  refused(() => readGameVersion(''), /Executavel.*ausente/);
  write();
  const steam = {channel: 'steam', version: '1.67.2.024037', code: '0.Steam-0.0.32'};
  expect(readGameVersion(executable), steam);
  expect(assertSupportedGameVersion(executable), steam);
  expect(assertSupportedGameVersion(path.join(directory, 'ts3w.EXE')), steam);
  refused(() => assertSupportedGameVersion(path.join(directory, 'TS3.exe')), /nao suportada.*TS3.exe/);
  fs.writeFileSync(sku, '\uFEFFGameVersion = 1.67.2.024037\nCode:0.Steam-0.0.32\n');
  expect(assertSupportedGameVersion(executable), steam);
  write('1.66.2.024037');
  refused(() => assertSupportedGameVersion(executable), /build validada usa TS3W.exe 1.67.2.024037/);
  write('1.67.2.024037', '0.Steam-0.0.31');
  refused(() => assertSupportedGameVersion(executable), /nao suportada/);
  write('1.67.2.024017', '0.RL-2.0.183');
  expect(readGameVersion(executable).channel, 'unknown');
  refused(() => assertSupportedGameVersion(executable), /nao suportada/);
  write('1.69.43.024017', '0.RL-2.0.183');
  refused(() => assertSupportedGameVersion(executable), /EA 1.69.*outra trilha/);
  write('1.68.2.024037');
  refused(() => assertSupportedGameVersion(executable), /nao suportada/);
  write('1.67.2.024037', 'unknown-channel');
  refused(() => assertSupportedGameVersion(executable), /nao suportada/);
  if (process.argv[2]) {
    fs.copyFileSync(process.argv[2], executable, fs.constants.COPYFILE_EXCL);
    expect(assertSupportedGameVersion(executable).version, steam.version);
    fs.appendFileSync(executable, 'modified fixture');
    refused(() => assertSupportedGameVersion(executable), /nao suportada/);
  }
  for (const contents of [
    'GameVersion = 1.67.2.024037\n', 'Code:0.Steam-0.0.32\n',
    'GameVersion = newest\nCode:0.Steam-0.0.32\n',
    'GameVersion = 1.67.2.024037\nCode:0.Steam-0.0.32\nCode:0.Steam-0.0.32\n',
    'GameVersion = 1.67.2.024037\nGameVersion = 1.66.2.024037\nCode:0.Steam-0.0.32\n',
    'GameVersion:1.67.2.024037\nCode:0.Steam-0.0.32\n',
    'GameVersion = 1.67.2.024037\nCode=0.Steam-0.0.32\n',
    'GameVersion = 1.67.2.024037\nCode:0.Steam-0.0.32\u0000\n',
  ]) {
    fs.writeFileSync(sku, contents);
    refused(() => assertSupportedGameVersion(executable), /SKU.*(validos|duplicado|malformado)/);
  }
  fs.writeFileSync(sku, ' '.repeat(16385));
  refused(() => readGameVersion(executable), /arquivo SKU invalido/);
  console.log(`Game version policy: ${checks} checks passed; Steam exact build, old/EA/unknown builds and malformed SKU; no game launched.`);
} finally {
  const resolved = path.resolve(directory);
  if (path.dirname(resolved) !== parent || !path.basename(resolved).startsWith('ts3-game-version-'))
    throw Error('Fixture cleanup escaped its temporary parent.');
  fs.rmSync(resolved, {recursive: true, force: true});
}
