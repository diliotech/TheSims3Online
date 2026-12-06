const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const assert = require('node:assert/strict');
const {computeCompatibility, networkEnvironment} = require('./network-client');

async function run() {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-base-compat-'));
  let checks = 0;
  function write(file, value) {fs.mkdirSync(path.dirname(file), {recursive: true}); fs.writeFileSync(file, value);}
  function check(value, message) {assert.ok(value, message); ++checks;}
  const config = {gameExecutable: path.join(directory, 'Game/Bin/TS3W.exe'), documents: path.join(directory, 'Documents')};
  const sku = path.join(path.dirname(config.gameExecutable), 'skuversion.txt');
  try {
    write(config.gameExecutable, 'inert executable fixture; never executed');
    write(sku, 'GameVersion = 1.67.2.024037\r\nCode:0.Steam-0.0.32\r\n');
    const base = await computeCompatibility(config);
    check(base.gameversion === '1.67.2.024037', 'handshake identifies the build independently of the storefront');
    check(base.contentmode === 'base-only-clean-profile-v1', 'handshake requires base game and clean runtime policy');
    write(path.join(directory, 'EP01/Game/Bin/skuversion.txt'), 'Installed expansion A');
    write(path.join(directory, 'SP03/Game/Bin/skuversion.txt'), 'Installed stuff pack B');
    check((await computeCompatibility(config)).content === base.content, 'disabled expansions on disk do not split base clients');
    write(path.join(directory, 'EP01/Game/Bin/skuversion.txt'), 'Different expansion revision');
    check((await computeCompatibility(config)).content === base.content, 'disabled expansion versions are excluded');
    write(path.join(config.documents, 'Electronic Arts/The Sims 3/Mods/Packages/extra.package'), 'different actual mod');
    check((await computeCompatibility(config)).content === base.content, 'server canonical compatibility ignores personal Mods');
    check((await computeCompatibility(config, config.documents)).content !== base.content, 'extra mods in a real runtime still fail compatibility');
    write(sku, 'GameVersion = 1.66.2.024037\r\nCode:0.Steam-0.0.32\r\n');
    await assert.rejects(computeCompatibility(config), /nao suportada/); ++checks;
    const env = networkEnvironment({identity: {slot: 2, playerId: 22, connectionNonce: 3, token: 'test', eventPort: 123, chatPort: 124},
      serverUrl: 'http://127.0.0.1:125', room: 'test', sessionDirectory: directory, documents: config.documents}, {TS3_MP_BASE_ONLY: '0'});
    check(env.TS3_MP_BASE_ONLY === '1' && env.TS3_MP_PLAYER_SLOT === '2', 'both player slots force the native policy despite inherited options');
    console.log(`Base-game compatibility: ${checks} checks passed; build gate, content policy, installed packs, loaded mods and runtime environment.`);
  } finally {
    const resolved = path.resolve(directory), temporary = path.resolve(os.tmpdir());
    if (path.dirname(resolved) !== temporary || !path.basename(resolved).startsWith('ts3-base-compat-')) throw Error('Unsafe fixture cleanup path.');
    fs.rmSync(resolved, {recursive: true, force: true});
  }
}
run().catch(error => {console.error(error.stack); process.exitCode = 1;});
