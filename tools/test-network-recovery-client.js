const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const net = require('node:net');
const crypto = require('node:crypto');
const {createNetworkServer, F} = require('./network-server');
const {wireHash, sha256, wireTokens} = require('./network-artifact-store');
const {prepareNetworkClient, networkEnvironment, leaveNetworkClient} = require('./network-client');
const {readResumeIdentity, recordRunningProfile, assertProfileAvailable} = require('./network-recovery-client');
const {closeLocalServerWhenIdle} = require('./network-launcher');
const {bridgeIdentity} = require('./direct-link-session');
const wire = values => values.map(value => {value = String(value); return `${value.length}:${value}`;}).join('');

async function run() {
  const directory = path.resolve(__dirname, '../artifacts/recovery-client-tests', crypto.randomUUID());
  const world = path.join(directory, 'World.sims3'); fs.mkdirSync(world, {recursive: true}); fs.writeFileSync(path.join(world, 'Meta.data'), 'canonical baseline');
  const compatibility = Object.fromEntries(['game','mod','bridge','overlay','content'].map(name => [name, sha256(name)]));
  const server = createNetworkServer({httpPort: 0, eventPort: 0, chatPort: 0, worldDirectory: world, storageDirectory: path.join(directory, 'server'), compatibility});
  const addresses = await server.listen();
  const config = {serverUrl: `http://127.0.0.1:${addresses.http.port}`, room: 'recovery', playerName: 'Same player',
    documents: path.join(directory, 'Documents'), identityDirectory: path.join(directory, 'private-identities')};
  const identityDocuments = config.documents;
  const firstDocuments = path.join(directory, 'runtime-one/Documents'), secondDocuments = path.join(directory, 'runtime-two/Documents');
  let client, resumed, socket, sequence = 0, checks = 0;
  let reopenedProxy;
  const check = (value, message) => {assert.ok(value, message); ++checks;};
  const revision = count => String((1n << 32n) | BigInt(count));
  try {
    const invite = {publicUrl: 'https://sample.app.lhr.life/', room: config.room, secret: 'a'.repeat(64)};
    config.bridgeIdentity = bridgeIdentity(invite);
    client = await prepareNetworkClient(config, {documents: firstDocuments, identityDocuments, compatibility, cacheRoot: path.join(directory, 'cache')});
    const sim = String(0x5453335000000000n + 1n), player = client.identity;
    check(player.incarnation === 1 && !player.restoring, 'first launch has server incarnation');
    const oldIdentity = readResumeIdentity(config, config.documents);
    check(oldIdentity.resumeKey === player.resumeKey, 'resume secret persisted privately at join');
    check(client.documents === firstDocuments && client.identityDocuments === identityDocuments, 'runtime and logical profile paths are separate');
    check(readResumeIdentity(config, firstDocuments) === null, 'temporary profile path never keys the persistent resume credential');
    const upload = async (key, bytes) => {
      const response = await fetch(config.serverUrl + '/rooms/recovery/artifacts/' + key, {method: 'PUT', headers: {Authorization: `Bearer ${player.token}`, 'X-Content-SHA256': sha256(bytes)}, body: bytes});
      assert.equal(response.status, 201); await response.arrayBuffer(); ++checks;
    };
    socket = net.connect({host: '127.0.0.1', port: addresses.event.port}); socket.setEncoding('utf8');
    let buffer = ''; const lines = [], waiting = [];
    socket.on('data', bytes => {buffer += bytes; while (buffer.includes('\n')) {const split = buffer.indexOf('\n'), line = buffer.slice(0, split); buffer = buffer.slice(split + 1); if (waiting.length) waiting.shift()(line); else lines.push(line);}});
    socket.on('error', () => {});
    await new Promise((resolve, reject) => {socket.once('connect', resolve); socket.once('error', reject);});
    const request = line => new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(Error('test relay timeout')), 3000);
      const receive = value => {clearTimeout(timer); resolve(value);};
      if (lines.length) receive(lines.shift()); else waiting.push(receive);
      socket.write(line + '\n');
    });
    const session = `${player.playerId}-${player.connectionNonce}`;
    assert.equal(await request(`HELLO ${session} ${player.token}`), 'WELCOME'); ++checks;
    const send = async (type, actor, target) => {const seq = sequence++; assert.equal(await request(`EVENT ${session} ${seq} ${type} ${sim} ${actor} ${target}`), `ACK ${session} ${seq}`); ++checks;};
    const family = Buffer.from('EA-exported-singleton-Sim-with-traits-and-skills-fixture');
    await upload('player-1-1.package', family); await send(0xffffffd0, 1, 1);
    const inventory = revision(1), manifestKey = `inventory/${sim}-${inventory}.wire`, packageKey = `inventory/${sim}-${inventory}.package`;
    const manifest = wire(['TS3INV1', sim, inventory, 0, 100, '1:0000000000000000', 0]);
    await upload(manifestKey, Buffer.from(manifest)); await upload(packageKey, Buffer.from('native-inventory-fixture'));
    await send(0xffffffa3, inventory, wireHash(manifest));
    const checkpointRevision = revision(2), familyKey = `checkpoints/${sim}-${checkpointRevision}.package`;
    await upload(familyKey, family);
    const checkpoint = wire(['TS3CHECK1', sim, 1, checkpointRevision, familyKey, inventory, manifestKey, packageKey, 12345, 10, 0, 10, 0, 0, 1, 1, 0, 999, 123]);
    await upload(`checkpoints/${sim}-${checkpointRevision}.wire`, Buffer.from(checkpoint));
    await send(F.CHECKPOINT, checkpointRevision, wireHash(checkpoint));
    check(server.room.players[0].checkpoint?.revision === checkpointRevision, 'server atomically confirms checkpoint');
    socket.destroy(); await new Promise(resolve => socket.once('close', resolve));
    for (let tries = 0; tries < 100 && !server.room.players[0].retired; ++tries) await new Promise(resolve => setTimeout(resolve, 5));
    check(server.room.players[0].retired, 'disconnect releases the connection');
    // Reopening an internet invitation creates a new loopback HTTP listener.
    // Proxy real requests to the same room to exercise the normal JOIN path.
    reopenedProxy = net.createServer(downstream => {
      const upstream = net.connect(addresses.http.port, '127.0.0.1');
      downstream.on('error', () => upstream.destroy()); upstream.on('error', () => downstream.destroy());
      downstream.on('close', () => upstream.destroy()); downstream.pipe(upstream).pipe(downstream);
    });
    await new Promise(resolve => reopenedProxy.listen(0, '127.0.0.1', resolve));
    config.serverUrl = 'http://127.0.0.1:' + reopenedProxy.address().port;
    check(readResumeIdentity(config, identityDocuments)?.playerId === player.playerId, 'changed bridge port preserves same player');
    for (const other of [{...invite, publicUrl: 'https://different.app.lhr.life/'}, {...invite, secret: 'b'.repeat(64)}])
      check(readResumeIdentity({...config, bridgeIdentity: bridgeIdentity(other)}, identityDocuments) === null, 'another invitation cannot receive the old credential');
    resumed = await prepareNetworkClient(config, {documents: secondDocuments, identityDocuments, compatibility, cacheRoot: path.join(directory, 'cache')});
    check(resumed.identity.slot === player.slot && resumed.identity.playerId === player.playerId, 'resume preserves player identity and slot');
    check(resumed.identity.incarnation === 2 && resumed.identity.restoring, 'resume increments incarnation and requests restoration');
    check(resumed.identity.token !== player.token && resumed.identity.resumeKey !== player.resumeKey, 'transient and persistent secrets rotate');
    check(resumed.sessionDirectory !== client.sessionDirectory && path.basename(resumed.sessionDirectory) === path.basename(client.sessionDirectory), 'incarnation has isolated cache with same room seed');
    const bootstrapText = fs.readFileSync(path.join(resumed.sessionDirectory, 'client-bootstrap.wire'), 'utf8'), bootstrap = wireTokens(bootstrapText);
    check(bootstrap.length === 21 && bootstrap[0] === 'TS3BOOT2' && bootstrap[1] === '2' && bootstrap[2] === '1', 'exact managed bootstrap schema is materialized');
    check(bootstrap[4] === familyKey && bootstrap[7] === inventory && bootstrap[8] === '12345', 'bootstrap references same stored Sim, inventory and funds');
    check(readResumeIdentity(config, config.documents).resumeKey === resumed.identity.resumeKey, 'rotated secret is persisted before launch');
    check(resumed.documents !== client.documents && resumed.identityDocuments === client.identityDocuments, 'reconnect uses another runtime folder with the same logical identity');
    check(fs.existsSync(client.saveDirectory) && resumed.saveDirectory !== client.saveDirectory, 'a different temporary profile preserves the old disposable save');
    check(!fs.existsSync(path.join(identityDocuments, 'Electronic Arts/The Sims 3/Saves')), 'canonical world download never writes to the logical personal profile');
    const env = networkEnvironment(resumed, {TS3_TEST_DOCUMENTS: identityDocuments, TS3_MP_DOCUMENTS: identityDocuments});
    check(env.TS3_TEST_DOCUMENTS === secondDocuments && env.TS3_MP_DOCUMENTS === secondDocuments, 'native redirection always selects runtime documents despite inherited personal paths');
    const publicManifest = fs.readFileSync(path.join(resumed.sessionDirectory, 'client-manifest.json'), 'utf8');
    check(!publicManifest.includes(resumed.identity.resumeKey) && !publicManifest.includes(resumed.identity.token) && !bootstrapText.includes(resumed.identity.resumeKey), 'runtime manifests never contain credentials');
    const oldResponse = await fetch(config.serverUrl + '/rooms/recovery/recovery', {headers: {Authorization: `Bearer ${player.token}`}});
    check(oldResponse.status === 401, 'old connection credential is revoked'); await oldResponse.arrayBuffer();
    const clear = recordRunningProfile(config, resumed, process.pid);
    assert.throws(() => assertProfileAvailable(config, config.documents), /instancia aberta/); ++checks;
    await assert.rejects(prepareNetworkClient(config, {documents: path.join(directory, 'runtime-three/Documents'), identityDocuments, compatibility}), /instancia aberta/); ++checks;
    check(server.room.players[0].incarnation === 2, 'another temporary path cannot bypass the active logical profile lock or rotate its identity');
    clear(); assert.doesNotThrow(() => assertProfileAvailable(config, config.documents)); ++checks;
    let localClosed = false;
    const closing = closeLocalServerWhenIdle(server).then(() => {localClosed = true;});
    await new Promise(resolve => setTimeout(resolve, 550));
    check(!localClosed, 'pair controller keeps server alive for a resumed player');
    await leaveNetworkClient(client).catch(() => {});
    check(!server.room.players[0].retired, 'old launcher cleanup cannot retire the resumed connection');
    await leaveNetworkClient(resumed); await closing;
    check(localClosed, 'local server closes after the last resumed player leaves');
    console.log(`Recovery launcher: ${checks} checks passed; real JOIN/checkpoint/resume across temporary profiles, stable locks, forced redirection and exact managed bootstrap.`);
  } finally {socket?.destroy(); if (resumed) await leaveNetworkClient(resumed).catch(() => {}); reopenedProxy?.close(); await server.close();}
}
run().catch(error => {console.error(error.stack); process.exitCode = 1;});
