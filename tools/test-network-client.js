const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const http = require('node:http');
const {createNetworkServer} = require('./network-server');
const {prepareNetworkClient, networkEnvironment, leaveNetworkClient, downloadFile, safeRelative, fileHash} = require('./network-client');

async function run() {
  const folder = path.resolve(__dirname, '../artifacts/network-client-tests', crypto.randomUUID());
  const world = path.join(folder, 'server-only-world'); fs.mkdirSync(path.join(world, 'nested'), {recursive: true});
  fs.writeFileSync(path.join(world, 'Meta.data'), 'test baseline metadata');
  fs.writeFileSync(path.join(world, 'world.nhd'), crypto.randomBytes(17013));
  fs.writeFileSync(path.join(world, 'nested', 'cafe.cache'), 'world file');
  const compatibility = Object.fromEntries(['game', 'mod', 'bridge', 'overlay', 'content'].map(key => [key, crypto.createHash('sha256').update(key).digest('hex')]));
  const server = createNetworkServer({httpPort: 0, eventPort: 0, chatPort: 0, worldDirectory: world, storageDirectory: path.join(folder, 'server-only-storage'), compatibility});
  const addresses = await server.listen(), serverUrl = `http://127.0.0.1:${addresses.http.port}`;
  const clients = []; let checks = 0;
  const check = (value, message) => {assert.ok(value, message); ++checks;};
  try {
    for (const computer of ['computer-A', 'computer-B']) {
      const config = {serverUrl, room: 'isolated', playerName: computer.replace('-', ' '), documents: path.join(folder, computer, 'Documents')};
      clients.push(await prepareNetworkClient(config, {compatibility, cacheRoot: path.join(folder, computer, 'private-cache')}));
    }
    const [a, b] = clients;
    check(a.identity.slot === 1 && b.identity.slot === 2, 'server assigns unique slots');
    check(a.identity.playerId !== b.identity.playerId, 'identities cannot collide with equal process IDs');
    check(a.sessionDirectory !== b.sessionDirectory && a.documents !== b.documents, 'cache and profiles are private per computer');
    check(path.basename(a.sessionDirectory) === path.basename(b.sessionDirectory), 'server session seed is identical despite different cache roots');
    check(a.saveName === b.saveName && a.saveDirectory !== b.saveDirectory, 'both clients materialize same canonical world independently');
    for (const name of ['Meta.data', 'world.nhd', 'nested/cafe.cache']) {
      const expected = await fileHash(path.join(world, name));
      for (const client of clients) check(await fileHash(path.join(client.saveDirectory, name)) === expected, 'real HTTP world download verified: ' + name);
    }
    const env = networkEnvironment(b, {USERPROFILE: 'unused', TS3_TEST_DOCUMENTS: 'old', TS3_TRACE_ONLY: '1'});
    check(env.TS3_MP_PLAYER_ID === 'player-2' && env.TS3_MP_CLIENT_ID === String(b.identity.playerId), 'runtime receives server identity without host role');
    check(env.TS3_MP_PLAYER_NAME === 'computer B', 'runtime preserves the player display name');
    check(env.TS3_MP_SESSION_DIR === b.sessionDirectory && env.TS3_MP_SERVER_HOST === '127.0.0.1', 'runtime gets private cache and configurable endpoint');
    check(!env.TS3_TRACE_ONLY && env.TS3_TEST_DOCUMENTS === b.documents && env.TS3_MP_DOCUMENTS === b.documents, 'both Documents paths are forced to the current runtime instead of inherited profiles');
    const manifest = fs.readFileSync(path.join(a.sessionDirectory, 'client-manifest.json'), 'utf8');
    check(!manifest.includes(a.identity.token) && !manifest.includes(b.identity.token), 'credentials are absent from cache manifest');
    const payload = crypto.randomBytes(4001), sha256 = crypto.createHash('sha256').update(payload).digest('hex');
    const own = path.join(a.sessionDirectory, 'player-1-1.package'); fs.writeFileSync(own, payload);
    const route = '/rooms/isolated/artifacts/player-1-1.package';
    const upload = await fetch(serverUrl + route, {method: 'PUT', headers: {Authorization: `Bearer ${a.identity.token}`, 'X-Content-SHA256': sha256}, body: payload});
    check(upload.status === 201, 'family package is uploaded over HTTP'); await upload.arrayBuffer();
    fs.unlinkSync(own);
    const remote = path.join(b.sessionDirectory, 'player-1-1.package');
    await downloadFile(serverUrl, route, remote, {size: payload.length, sha256}, b.identity.token);
    check(fs.readFileSync(remote).equals(payload), 'other computer downloads family even after original local copy is removed');
    const bad = http.createServer((req, res) => {res.writeHead(200, {'Content-Length': 3}); res.end('bad');});
    await new Promise(resolve => bad.listen(0, '127.0.0.1', resolve));
    try {
      const target = path.join(folder, 'bad-download');
      await assert.rejects(downloadFile(`http://127.0.0.1:${bad.address().port}`, '/file', target, {size: 3, sha256: '0'.repeat(64)}, 'test'), /Integridade/); ++checks;
      check(!fs.existsSync(target) && !fs.readdirSync(folder).some(name => name.startsWith('bad-download.download-')), 'corrupt download leaves no final or temporary file');
    } finally {await new Promise(resolve => bad.close(resolve));}
    for (const name of ['../escape', '/absolute', 'C:/absolute', 'part/../escape', 'CON.txt', 'bad\\path', 'dir./file']) {
      assert.throws(() => safeRelative(name)); ++checks;
    }
    const refused = {...compatibility, mod: 'different-version'};
    await assert.rejects(prepareNetworkClient({serverUrl, room: 'isolated', playerName: 'wrong', documents: path.join(folder, 'rejected')}, {compatibility: refused}), /409|compatib/); ++checks;
    console.log(`Network client: ${checks} checks passed; canonical world and family received over HTTP into two independent computer profiles.`);
  } finally {
    await Promise.allSettled(clients.map(leaveNetworkClient)); await server.close();
  }
}
run().catch(error => {console.error(error.stack); process.exitCode = 1;});
