const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const {createNetworkServer, F} = require('./network-server');
const {sha256, wireHash} = require('./network-artifact-store');
const {deriveClaims} = require('./server-wire-claims');
const sim = String(0x5453335000000001n);
const wire = values => values.map(value => {value = String(value); return `${value.length}:${value}`;}).join('');
const revision = (incarnation, count) => String(BigInt(incarnation) << 32n | BigInt(count));
const compatibility = Object.fromEntries(['game', 'mod', 'bridge', 'overlay', 'content'].map(key => [key, sha256(key)]));
let checks = 0;
function check(actual, expected, message) {assert.deepEqual(actual, expected, message); ++checks;}
async function run() {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-recovery-robustness-'));
  const worldDirectory = path.join(directory, 'World.sims3'), storageDirectory = path.join(directory, 'server');
  fs.mkdirSync(worldDirectory); fs.writeFileSync(path.join(worldDirectory, 'Meta.data'), 'inert world fixture');
  const server = createNetworkServer({httpPort: 0, eventPort: 0, chatPort: 0, worldDirectory, storageDirectory, compatibility});
  const addresses = await server.listen(), url = `http://127.0.0.1:${addresses.http.port}`, sockets = [];
  async function http(route, {player, method = 'GET', data, bytes} = {}) {
    const response = await fetch(url + route, {method, headers: {
      ...(player ? {Authorization: `Bearer ${player.token}`} : {}),
      ...(data !== undefined ? {'Content-Type': 'application/json'} : {}),
      ...(bytes ? {'X-Content-SHA256': sha256(bytes)} : {}),
    }, body: data !== undefined ? JSON.stringify(data) : bytes});
    return {status: response.status, body: await response.json()};
  }
  const join = extra => http('/rooms/test/join', {method: 'POST', data: {name: 'Same player', compatibility, ...extra}});
  const upload = async (player, key, content) => {
    const result = await http('/rooms/test/artifacts/' + key, {method: 'PUT', player, bytes: Buffer.from(content)});
    check(result.status, 201, 'artifact accepted');
  };
  async function connect(player) {
    const socket = net.connect(addresses.event.port, '127.0.0.1'); sockets.push(socket); socket.setEncoding('utf8'); socket.on('error', () => {});
    const lines = [], waiters = []; let buffered = '', sequence = 0;
    socket.on('data', chunk => {
      buffered += chunk;
      while (buffered.includes('\n')) {
        const index = buffered.indexOf('\n'), line = buffered.slice(0, index); buffered = buffered.slice(index + 1);
        if (waiters.length) waiters.shift()(line); else lines.push(line);
      }
    });
    const request = text => {
      const answer = lines.length ? Promise.resolve(lines.shift()) : new Promise((resolve, reject) => {
        const timer = setTimeout(() => reject(Error('relay timeout at ' + text.split(' ').filter((_, index) => index === 0 || index === 3).join(' '))), 3000);
        waiters.push(line => {clearTimeout(timer); resolve(line);});
      });
      socket.write(text + '\n'); return answer;
    };
    await new Promise((resolve, reject) => {socket.once('connect', resolve); socket.once('error', reject);});
    const session = `${player.playerId}-${player.connectionNonce}`;
    const ownSim = String(BigInt(sim) + BigInt(player.slot - 1));
    check(await request(`HELLO ${session} ${player.token}`), 'WELCOME');
    return {disconnect() {socket.destroy();}, async event(type, actor, target, logicalSim = ownSim) {
      const count = sequence++;
      check(await request(`EVENT ${session} ${count} ${type} ${logicalSim} ${actor} ${target}`), `ACK ${session} ${count}`);
    }, async drain() {
      const events = [];
      for (let count = 0; count < 50; ++count) {
        const line = await request('POLL'); if (line === 'NONE') return events;
        const values = line.split(' '); check(values[0], 'MSG');
        events.push({type: Number(values[3]), sim: values[4], actor: values[5], target: values[6]});
        check(await request(`DELACK ${values[1]} ${values[2]}`), 'DELIVERED');
      }
      throw Error('Unexpected unbounded relay queue.');
    }};
  }
  async function checkpoint(player, peer, x, {fish = false, confirm = true, counter = 1, registered = false} = {}) {
    const sim = String(0x5453335000000000n + BigInt(player.slot));
    if (!registered) {
      await upload(player, `player-${player.slot}-${player.incarnation}.package`, 'inert singleton family fixture');
      await peer.event(0xffffffd0, player.slot, player.incarnation);
    }
    const generation = revision(player.incarnation, counter), id = revision(player.incarnation, counter + 1);
    const manifestKey = `inventory/${sim}-${generation}.wire`, packageKey = `inventory/${sim}-${generation}.package`;
    const items = fish ? [sim, 571, 0, 0, 1, 0, 'game|Fish', 0] : [];
    const manifest = wire(['TS3INV1', sim, generation, 0, 100, '1:0000000000000000', fish ? 1 : 0, ...items]);
    await upload(player, manifestKey, manifest); await upload(player, packageKey, 'inert inventory fixture');
    await peer.event(0xffffffa3, generation, wireHash(manifest));
    if (!confirm) return;
    const familyKey = `checkpoints/${sim}-${id}.package`;
    await upload(player, familyKey, 'inert singleton family fixture');
    const payload = wire(['TS3CHECK1', sim, player.incarnation, id, familyKey, generation, manifestKey, packageKey,
      10000, x, 0, x, 0, 0, 1, 1, 0, 999, 123]);
    await upload(player, `checkpoints/${sim}-${id}.wire`, payload);
    await peer.event(F.CHECKPOINT, id, wireHash(payload));
    check(server.room.players[player.slot - 1].checkpoint.revision, id, 'checkpoint confirmed');
  }
  try {
    const first = (await join()).body, peer1 = await connect(first);
    await checkpoint(first, peer1, 10);
    const f32 = value => {const b = Buffer.alloc(4); b.writeFloatLE(value); return BigInt(b.readUInt32LE());};
    await peer1.event(0xffffffa0, f32(20), 1n << 32n | f32(20));
    await peer1.event(0xffffffa1, f32(1) << 32n, 1n << 32n);
    await peer1.event(0xffffffa2, 123, 1n << 32n);
    check(server.room.players[0].canonicalState.position.x, 20);
    await http('/rooms/test/leave', {method: 'POST', player: first});
    const secondResult = await join({resumeKey: first.resumeKey}), second = secondResult.body;
    check(secondResult.status, 201); check(second.checkpoint.position.x, 20, 'first resume may use newer state from same incarnation');
    const peer2 = await connect(second);
    await checkpoint(second, peer2, 30);
    await http('/rooms/test/leave', {method: 'POST', player: second});
    const thirdResult = await join({resumeKey: second.resumeKey}), third = thirdResult.body;
    check(thirdResult.status, 201);
    check(third.checkpoint.position.x, 30, 'second resume must not overlay a previous incarnation transform onto a new checkpoint');
    check(third.checkpoint.incarnation, 2);
    await http('/rooms/test/leave', {method: 'POST', player: third});
    const metadata = path.join(storageDirectory, 'active-room.json'), saved = fs.readFileSync(metadata, 'utf8'), session = server.room.sessionId;
    for (const fresh of ['false', 1, [], {}, null]) {
      check((await join({fresh})).status, 400, 'fresh must be a boolean before room mutation');
      check(server.room.sessionId, session, 'malformed fresh preserves in-memory room');
      check(fs.readFileSync(metadata, 'utf8'), saved, 'malformed fresh preserves confirmed checkpoint on disk');
    }
    check((await join({fresh: true, resumeKey: third.resumeKey})).status, 400, 'fresh cannot destroy the room then attempt a resume');
    check(server.room.sessionId, session);
    check(fs.readFileSync(metadata, 'utf8'), saved);
    check((await http('/rooms/test/join', {method: 'POST', data: null})).status, 400, 'null join is malformed input, not an internal error');
    for (const resumeKey of [[third.resumeKey], {value: third.resumeKey}]) {
      check((await join({resumeKey})).status, 400, 'resume credentials must be strings, without JSON coercion');
      check(fs.readFileSync(metadata, 'utf8'), saved, 'invalid credential type preserves checkpoint');
    }
    const fourth = await join({fresh: false, resumeKey: third.resumeKey});
    check(fourth.status, 201, 'explicit false retains normal resume flow');
    check(fourth.body.playerId, first.playerId); check(fourth.body.incarnation, 4); check(fourth.body.checkpoint.position.x, 30);
    const peer4 = await connect(fourth.body), initialRoster = await peer4.drain();
    check(initialRoster.some(item => item.type === F.REJOIN && item.sim === String(BigInt(sim) + 1n)), false, 'peer two is absent until its first JOIN');
    await upload(fourth.body, 'player-1-4.package', 'inert singleton family fixture');
    await peer4.event(0xffffffd0, 1, 4);
    const commandId = revision(4, 100), command = wire(['TS3IW4', 'Definition', wire(['Definition', '0']), 'Interaction', 'game', '1000', 'Sim', ...Array(7).fill('null'), 'bool', '0', '0']);
    const checksum = wireHash(command), claims = [...deriveClaims(command, sim)];
    await upload(fourth.body, `actions/${sim}-${commandId}.wire`, command);
    await upload(fourth.body, `actions/${sim}-${commandId}.claims`, wire(['TS3CLAIM1', sim, commandId, checksum, claims.length, ...claims]));
    await peer4.event(F.COMMAND, commandId, checksum);
    const early = await peer4.drain();
    check(early.some(item => item.type === F.LIFECYCLE && item.actor === commandId && item.target === '3'), true, 'not-ready action is rejected');
    check(early.some(item => item.type === F.FINAL && item.actor === commandId), true, 'rejected action has a final tombstone');
    await peer4.event(F.READY, 4, fourth.body.checkpoint.revision); await peer4.drain();
    await peer4.event(F.COMMAND, commandId, checksum);
    check((await peer4.drain()).some(item => item.type === F.COMMAND), false, 'a new relay sequence cannot resurrect the rejected root after readiness');
    check(server.coordinator.resources.size, 0, 'repeated finalized root acquires no resources');
    check(server.relay.actionStates.get(`${sim}:${commandId}`).finalized, true, 'repeated root retains its final tombstone');
    const propose = async counter => {
      const id = revision(4, counter);
      await upload(fourth.body, `actions/${sim}-${id}.wire`, command);
      await upload(fourth.body, `actions/${sim}-${id}.claims`, wire(['TS3CLAIM1', sim, id, checksum, claims.length, ...claims]));
      await peer4.event(F.COMMAND, id, checksum); return id;
    };
    const active = await propose(101);
    check((await peer4.drain()).some(item => item.type === F.COMMAND && item.actor === active), true, 'ready singleton can start an action');
    await peer4.event(F.LIFECYCLE, active, 1n << 32n | 2n); await peer4.drain();
    const waiting = await propose(105);
    check(server.coordinator.pending.has(`${sim}:${waiting}`), true, 'completed author may queue a successor while replicas still drain');
    check((await peer4.drain()).some(item => item.type === F.COMMAND), false, 'successor is deferred before the newcomer joins');
    const newcomer = await join();
    check(newcomer.status, 201); check(newcomer.body.slot, 2);
    const joinedEvents = await peer4.drain();
    check(joinedEvents.filter(item => item.type === F.REJOIN), [{type: F.REJOIN, sim: String(BigInt(sim) + 1n), actor: '1', target: '0'}], 'first JOIN announces the new incarnation to connected players before D0');
    const noticeIndex = joinedEvents.findIndex(item => item.type === F.REJOIN);
    const stopIndex = joinedEvents.findIndex(item => item.type === F.LIFECYCLE && item.actor === active && item.target === '3');
    check(stopIndex > noticeIndex && noticeIndex >= 0, true, 'new generation is announced before active roots are cancelled');
    check(joinedEvents.some(item => item.type === F.FINAL && item.actor === waiting), true, 'join finalizes unstarted pending roots too');
    check(server.coordinator.pending.has(`${sim}:${waiting}`), false, 'pending successor is removed before active claims can drain');
    check(server.coordinator.busy(sim), true, 'join cancellation retains claims until existing replicas drain');
    check(joinedEvents.some(item => item.type === F.COMMAND), false, 'first JOIN never replays old commands');
    const blocked = await propose(102);
    const blockedEvents = await peer4.drain();
    check(blockedEvents.some(item => item.type === F.LIFECYCLE && item.actor === blocked && item.target === '3'), true, 'fresh not-ready player blocks new actions');
    await peer4.event(F.DRAIN, active, 1n << 32n | 1n);
    check((await peer4.drain()).some(item => item.type === F.COMMAND && item.actor === waiting), false, 'predecessor drain cannot grant the pre-join successor');
    check(server.coordinator.busy(sim), false, 'old group releases only after its actual recipient drains');
    const stillBlocked = await propose(103);
    check((await peer4.drain()).some(item => item.type === F.COMMAND && item.actor === stillBlocked), false, 'fresh readiness barrier remains after the old group drains');
    const peerB = await connect(newcomer.body), newcomerRoster = await peerB.drain();
    check(newcomerRoster.some(item => item.type === F.COMMAND), false, 'new socket receives no interrupted action replay');
    await upload(newcomer.body, 'player-2-1.package', 'inert singleton family fixture');
    await peerB.event(0xffffffd0, 2, 1); await peerB.event(F.READY, 1, 0); await peerB.drain(); await peer4.drain();
    await peer4.event(F.COMMAND, waiting, checksum);
    check((await peer4.drain()).some(item => item.type === F.COMMAND && item.actor === waiting), false, 'pending root canceled at join cannot revive after newcomer readiness');
    check((await peerB.drain()).some(item => item.type === F.COMMAND && item.actor === waiting), false, 'newcomer never receives the canceled successor');
    const next = await propose(104);
    check((await peer4.drain()).some(item => item.type === F.COMMAND && item.actor === next), true, 'new root is admitted after newcomer readiness');
    check((await peerB.drain()).some(item => item.type === F.COMMAND && item.actor === next), true, 'new root reaches the newcomer');
    await peer4.event(F.DRAIN, next, 1n << 32n | 1n);
    check(server.coordinator.busy(sim), true, 'new action expects newcomer receipt too');
    await peerB.event(F.DRAIN, next, 2n << 32n | 1n, sim);
    check(server.coordinator.busy(sim), false, 'new group finalizes after both recipients drain');
    // Exercise both cut points with one logical fish and real HTTP/relay traffic.
    await checkpoint(fourth.body, peer4, 30, {registered: true});
    await checkpoint(fourth.body, peer4, 30, {fish: true, confirm: false, counter: 3, registered: true});
    async function dropAndResume(player, peer) {
      peer.disconnect();
      for (let i = 0; i < 100 && server.room.players[0].connected; i++)
        await new Promise(resolve => setTimeout(resolve, 10));
      const response = await join({resumeKey: player.resumeKey});
      check(response.status, 201);
      check(response.body.playerId, player.playerId);
      check(server.room.players[1].ready, true, 'survivor remains ready');
      return response.body;
    }
    const beforeConfirm = await dropAndResume(fourth.body, peer4);
    check(beforeConfirm.checkpoint.inventory.generation, revision(4, 1), 'unconfirmed fish cannot replace empty checkpoint');
    const peer5 = await connect(beforeConfirm);
    await peer5.event(F.READY, 5, beforeConfirm.checkpoint.revision);
    await checkpoint(beforeConfirm, peer5, 30, {fish: true});
    const afterConfirm = await dropAndResume(beforeConfirm, peer5);
    check(require('./check-fishing-checkpoint').inventoryCounts(storageDirectory).fish.length, 1);
    const fishManifest = await fetch(url + '/rooms/test/artifacts/' + afterConfirm.checkpoint.inventory.manifestKey,
      {headers: {Authorization: 'Bearer ' + afterConfirm.token}});
    check(fishManifest.status, 200);
    const tokens = require('./network-artifact-store').wireTokens(await fishManifest.text());
    check(tokens.slice(6), ['1', sim, '571', '0', '0', '1', '0', 'game|Fish', '0'], 'confirmed identity restores exactly one fish');
    await http('/rooms/test/leave', {method: 'POST', player: afterConfirm});
    const survivor = newcomer.body, survivorSim = String(BigInt(sim) + 1n), survivorCommand = revision(1, 205);
    const survivorClaims = [...deriveClaims(command, survivorSim)];
    await upload(survivor, `actions/${survivorSim}-${survivorCommand}.wire`, command);
    await upload(survivor, `actions/${survivorSim}-${survivorCommand}.claims`,
      wire(['TS3CLAIM1', survivorSim, survivorCommand, checksum, survivorClaims.length, ...survivorClaims]));
    await peerB.event(F.COMMAND, survivorCommand, checksum);
    check(server.coordinator.busy(survivorSim), true, 'survivor starts a short action');
    const returning = join({resumeKey: afterConfirm.resumeKey});
    for (let i = 0; i < 100 && !server.coordinator.joinWaiting; i++) await new Promise(resolve => setTimeout(resolve, 10));
    check(server.coordinator.joinWaiting, true);
    check((await join({resumeKey: afterConfirm.resumeKey})).status, 409, 'overlapping join cannot race the first');
    await peerB.event(F.DRAIN, survivorCommand, 2n << 32n | 1n);
    await checkpoint(survivor, peerB, 40, {registered: true});
    check((await returning).status, 201, 'return after naturally drained action and checkpoint');
    check(server.room.players[0].ready, false, 'returning client is still loading');
    await checkpoint(survivor, peerB, 45, {registered: true, fish: true, counter: 3});
    check(require('./check-fishing-checkpoint').inventoryCounts(storageDirectory, 2).fish.length, 1,
      'established peer can confirm its own settled catch while the returning client loads');
    check((await peerB.drain()).some(item => item.type === F.LIFECYCLE && item.actor === survivorCommand && item.target === '3'), false, 'completed action was not cancelled by join');
    console.log(`Recovery robustness: ${checks} checks passed; checkpoint generations, strict JOIN modes, first-join roster and finalized action replay.`);
  } finally {
    sockets.forEach(socket => socket.destroy()); await server.close();
    const target = path.resolve(directory), parent = path.resolve(os.tmpdir());
    if (path.dirname(target) !== parent || !path.basename(target).startsWith('ts3-recovery-robustness-')) throw Error('Unsafe fixture cleanup.');
    fs.rmSync(target, {recursive: true, force: true});
  }
}
run().catch(error => {console.error(error.stack); process.exitCode = 1;});
