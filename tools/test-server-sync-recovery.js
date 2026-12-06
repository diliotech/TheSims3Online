const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const crypto = require('node:crypto');
const {createNetworkServer, PROTOCOL, F} = require('./network-server');
const {wireHash, sha256, wireTokens} = require('./network-artifact-store');
const {deriveClaims} = require('./server-wire-claims');
const BASE = 0x5453335000000000n, simA = String(BASE + 1n), simB = String(BASE + 2n);
const wire = values => values.map(value => {value = String(value); return `${value.length}:${value}`;}).join('');
const revision = (incarnation, counter) => String((BigInt(incarnation) << 32n) | BigInt(counter));
const compatibility = Object.fromEntries(['game', 'mod', 'bridge', 'overlay', 'content'].map(value => [value, sha256(value)]));
let checks = 0;
const check = (actual, expected, message) => {assert.deepEqual(actual, expected, message); ++checks;};
const command = target => wire(['TS3IW4', 'Definition', wire(['Definition', '0']), 'Interaction', 'game', target, 'Sim', ...Array(7).fill('null'), 'bool', '0', '0']);
function connect(port, player) {
  const socket = net.connect({host: '127.0.0.1', port}); socket.setEncoding('utf8');
  const lines = [], waiters = []; let buffer = '';
  socket.on('error', () => {});
  socket.on('data', bytes => {buffer += bytes; while (buffer.includes('\n')) {const n = buffer.indexOf('\n'), line = buffer.slice(0, n); buffer = buffer.slice(n + 1); const resolve = waiters.shift(); if (resolve) resolve(line); else lines.push(line);}});
  const next = () => lines.length ? Promise.resolve(lines.shift()) : new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(Error('Relay response timeout')), 3000); waiters.push(line => {clearTimeout(timer); resolve(line);});
  });
  const session = `${player.playerId}-${player.connectionNonce}`;
  return {socket, session, player, sequence: 0, async start() {await new Promise((resolve, reject) => {socket.once('connect', resolve); socket.once('error', reject);}); check(await this.request(`HELLO ${session} ${player.token}`), 'WELCOME'); return this;},
    request(line) {socket.write(line + '\n'); return next();}};
}
async function drain(peer) {
  const events = [];
  for (let i = 0; i < 100; ++i) {
    const line = await peer.request('POLL'); if (line === 'NONE') return events;
    const fields = line.split(' '); check(fields[0], 'MSG');
    events.push({source: fields[1], sequence: fields[2], type: Number(fields[3]), sim: fields[4], actor: fields[5], target: fields[6]});
    check(await peer.request(`DELACK ${fields[1]} ${fields[2]}`), 'DELIVERED');
  }
  throw Error('Unbounded replay queue');
}
async function event(peer, type, sim, actor, target) {
  const sequence = peer.sequence++;
  check(await peer.request(`EVENT ${peer.session} ${sequence} ${type} ${sim} ${actor} ${target}`), `ACK ${peer.session} ${sequence}`);
}
async function expectClose(peer, line) {
  await new Promise((resolve, reject) => {const timer = setTimeout(() => reject(Error('Expected rejection')), 3000); peer.socket.once('close', () => {clearTimeout(timer); resolve();}); peer.socket.write(line + '\n');}); ++checks;
}
async function run() {
  const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-sync-recovery-')), worldDirectory = path.join(temporary, 'World.sims3');
  fs.mkdirSync(worldDirectory); fs.writeFileSync(path.join(worldDirectory, 'Meta.data'), 'world');
  const diagnostics = [];
  const storageDirectory = path.join(temporary, 'server'), options = {httpPort: 0, eventPort: 0, chatPort: 0, worldDirectory, storageDirectory, compatibility, onLog: row => diagnostics.push(row)};
  let server = createNetworkServer(options), addresses = await server.listen(), base = `http://127.0.0.1:${addresses.http.port}`;
  const sockets = [];
  const http = async (route, {method = 'GET', player, data, bytes, headers = {}} = {}) => {
    const response = await fetch(base + route, {method, headers: {...(player ? {Authorization: `Bearer ${player.token}`} : {}), ...headers,
      ...(data ? {'Content-Type': 'application/json'} : {})}, body: data ? JSON.stringify(data) : bytes});
    const body = Buffer.from(await response.arrayBuffer());
    return {status: response.status, bytes: body, json: response.headers.get('content-type')?.includes('application/json') ? JSON.parse(body.toString()) : null};
  };
  const join = (name, extra = {}) => http('/rooms/test/join', {method: 'POST', data: {name, compatibility, ...extra}});
  const upload = (player, key, bytes) => http('/rooms/test/artifacts/' + key, {method: 'PUT', player, bytes, headers: {'X-Content-SHA256': sha256(bytes)}});
  const makeCommand = async (player, number, target) => {
    const sim = String(BASE + BigInt(player.slot)), id = revision(player.incarnation, number), text = command(target), checksum = wireHash(text), claims = [...deriveClaims(text, sim)];
    check((await upload(player, `actions/${sim}-${id}.wire`, Buffer.from(text))).status, 201);
    check((await upload(player, `actions/${sim}-${id}.claims`, Buffer.from(wire(['TS3CLAIM1', sim, id, checksum, claims.length, ...claims])))).status, 201);
    return {sim, id, checksum};
  };
  const proposal = (peer, item) => event(peer, F.COMMAND, item.sim, item.id, item.checksum);
  const done = (peer, item, sample = 1n) => event(peer, F.DRAIN, item.sim, item.id, String(BigInt(peer.player.slot) << 32n | sample));
  const family = Buffer.from('serialized-singleton-family-stable-Sim-identity');
  try {
    check((await http('/status')).json.protocol, PROTOCOL);
    check((await http('/rooms/test/world/manifest')).status, 401);
    for (const invalidName of ['A', 'A  B', ' A', 'Admin;shutdown', '<script>', 'User\nX', 'User\u202eX', 'A'.repeat(25)])
      check((await join(invalidName)).status, 400);
    const a = (await join('Alice')).json, b = (await join('Bob')).json;
    check(a.incarnation, 1); check(a.slot, 1); check(b.slot, 2); check(a.playerId === b.playerId, false);
    check(a.resumeKey.length, 64); check(a.sessionId, b.sessionId);
    check((await http('/rooms/test/world/manifest', {player: {...a, token: '0'.repeat(64)}})).status, 401);
    const manifest = (await http('/rooms/test/world/manifest', {player: a})).json;
    for (const player of [a, b]) for (const file of manifest.files) {
      const downloaded = await http('/rooms/test/world/files/' + encodeURIComponent(file.path), {player});
      check(downloaded.status, 200); check(sha256(downloaded.bytes), file.sha256);
    }
    for (const malicious of ['%2e%2e%2foutside.package', 'actions%5c..%5csecret', 'C%3a%2fsecret', 'actions//empty.wire'])
      check((await http('/rooms/test/artifacts/' + malicious, {player: a})).status, 400);
    check((await upload(a, 'player-2-1.package', family)).status, 403);
    check((await http('/rooms/test/artifacts/player-1-1.package', {method: 'PUT', player: a, bytes: family, headers: {'X-Content-SHA256': '0'.repeat(64)}})).status, 422);
    let pa, pb;
    if (process.platform === 'win32') {
      const stateFile = path.join(storageDirectory, 'active-room.json'), rename = fs.renameSync;
      let failures = 2, attempts = 0;
      fs.renameSync = function(source, target) {
        if (target === stateFile) {
          ++attempts;
          if (failures-- > 0) throw Object.assign(Error('simulated sharing violation'), {code: 'EPERM'});
        }
        return rename(source, target);
      };
      try {
        pa = await connect(addresses.event.port, a).start();
        check(attempts, 3, 'Windows sharing violation retried before HELLO completed');
        const previous = fs.readFileSync(stateFile);
        failures = 6; attempts = 0;
        pb = await connect(addresses.event.port, b).start();
        check(diagnostics.some(row => row.type === 'room-storage-error' && row.code === 'EPERM'), true);
        // A sharing violation never truncates or removes the previous file.
        check(JSON.parse(previous).sessionId, JSON.parse(fs.readFileSync(stateFile)).sessionId);
        for (let i = 0; i < 150 && attempts <= 6; ++i) await new Promise(resolve => setTimeout(resolve, 10));
        check(attempts > 6, true, 'deferred presence snapshot retried after the external reader released its handle');
        check(fs.readdirSync(storageDirectory).some(name => name.startsWith('active-room.json.tmp-')), false);
      } finally {fs.renameSync = rename;}
    } else {
      pa = await connect(addresses.event.port, a).start();
      pb = await connect(addresses.event.port, b).start();
    }
    sockets.push(pa.socket, pb.socket);
    const roster = await drain(pa); await drain(pb);
    check(new Set(roster.filter(item => item.type === F.REJOIN).map(item => item.sequence)).size, 2, 'server roster sequences must be unique');
    for (const [player, peer] of [[a, pa], [b, pb]]) {
      check((await upload(player, `player-${player.slot}-1.package`, family)).status, 201);
      await event(peer, 0xffffffd0, String(BASE + BigInt(player.slot)), player.slot, 1);
      await event(peer, F.READY, String(BASE + BigInt(player.slot)), 1, 0);
    }
    await drain(pa); await drain(pb);
    const first = await makeCommand(a, 100, simB); await proposal(pa, first);
    check((await drain(pa)).filter(item => item.type === F.COMMAND).length, 1);
    check((await drain(pb)).filter(item => item.type === F.COMMAND).length, 1);
    check(server.coordinator.resources.size, 2);
    const opposing = await makeCommand(b, 100, simA); await proposal(pb, opposing);
    const waitingA = await drain(pa), waitingB = await drain(pb);
    check(waitingA.some(item => item.type === F.LIFECYCLE && item.actor === opposing.id && item.target === '3'), false);
    check(waitingB.some(item => item.type === F.COMMAND), false, 'conflicting command waits for current social claim');
    check(server.coordinator.pending.size, 1);
    check(await pb.request('PING 7'), 'PONG 7', 'queued conflict must not disconnect client');
    await event(pa, F.LIFECYCLE, first.sim, first.id, (1n << 32n) | 2n); await drain(pa); await drain(pb);
    await done(pa, first, 43n); check(server.coordinator.resources.size, 2, 'owner completion/drain cannot release remote live claims');
    check(diagnostics.some(row => row.type === 'action-posture-divergence'), false, 'one receipt cannot establish a posture mismatch');
    const successor = await makeCommand(a, 101, simB); await proposal(pa, successor);
    check(server.coordinator.pending.size, 2); check((await drain(pa)).some(item => item.type === F.COMMAND), false);
    await done(pb, first, 87n);
    check(diagnostics.filter(row => row.type === 'action-posture-divergence'),
      [{type: 'action-posture-divergence', sim: first.sim, command: first.id, samples: [10, 21]}],
      'different final postures are logged on the same command');
    check(server.coordinator.pending.size, 1);
    check((await drain(pa)).some(item => item.type === F.COMMAND && item.actor === opposing.id), true);
    check((await drain(pb)).some(item => item.type === F.COMMAND && item.actor === opposing.id), true);
    await event(pb, F.LIFECYCLE, opposing.sim, opposing.id, (2n << 32n) | 4n); await drain(pa); await drain(pb);
    await done(pa, opposing); await done(pb, opposing);
    check(server.coordinator.pending.size, 0);
    check((await drain(pa)).some(item => item.type === F.COMMAND && item.actor === successor.id), true);
    check((await drain(pb)).some(item => item.type === F.COMMAND && item.actor === successor.id), true);
    await event(pb, F.LIFECYCLE, successor.sim, successor.id, (2n << 32n) | 4n); await drain(pa); await drain(pb);
    await done(pa, successor); await done(pb, successor); await drain(pa); await drain(pb);
    check(server.coordinator.resources.size, 0);
    const independentA = await makeCommand(a, 200, '1000'), independentB = await makeCommand(b, 200, '1001');
    await proposal(pa, independentA); await proposal(pb, independentB); await drain(pa); await drain(pb);
    check(server.coordinator.resources.size, 4, 'independent object interactions remain parallel');

    const generation = revision(1, 1), invManifest = `inventory/${simA}-${generation}.wire`, invPackage = `inventory/${simA}-${generation}.package`;
    const inventoryText = wire(['TS3INV3', 'inventory-fixture']);
    check((await upload(a, invManifest, Buffer.from(inventoryText))).status, 201);
    check((await upload(a, invPackage, Buffer.from('stable inventory identities'))).status, 201);
    await event(pa, 0xffffffa3, simA, generation, wireHash(inventoryText));
    const cpRevision = revision(1, 300), cpFamily = `checkpoints/${simA}-${cpRevision}.package`;
    check((await upload(a, cpFamily, family)).status, 201);
    const f32 = value => {const buf = Buffer.alloc(4); buf.writeFloatLE(value); return BigInt(buf.readUInt32LE());};
    const ownerFishing = '0:' + f32(1474.40088), replicaFishing = '0:' + f32(1466.26685);
    const cpText = wire(['TS3CHECK1', simA, 1, cpRevision, cpFamily, generation, invManifest, invPackage, 20000, 10, 0, 10, 0, 0, 1, 1, 0, '999', 123, ownerFishing]);
    check((await upload(a, `checkpoints/${simA}-${cpRevision}.wire`, Buffer.from(cpText))).status, 201);
    await event(pa, F.CHECKPOINT, simA, cpRevision, wireHash(cpText));
    check(server.room.players[0].checkpoint, null, 'busy checkpoint must not replace safe snapshot'); await drain(pa); await drain(pb);
    for (const item of [independentA, independentB]) {await done(pa, item); await done(pb, item);}
    await drain(pa); await drain(pb);
    const relationRevision = revision(1, 600), relationText = wire(['TS3RS1', simA, simB, relationRevision, 0, 0]);
    check((await upload(b, `actions/relationship-2-${relationRevision}.wire`, Buffer.from(relationText))).status, 201);
    await event(pb, 0xffffffb3, simB, relationRevision, wireHash(relationText));
    check((await drain(pa)).some(item => item.type === 0xffffffb3), true); check((await drain(pb)).some(item => item.type === 0xffffffb3), true);
    const unselectedRevision = revision(1, 601), unselectedText = wire(['TS3RS1', simA, simB, unselectedRevision, 0, 0]);
    check((await upload(a, `actions/relationship-1-${unselectedRevision}.wire`, Buffer.from(unselectedText))).status, 201);
    await event(pa, 0xffffffb3, simA, unselectedRevision, wireHash(unselectedText));
    check((await drain(pa)).some(item => item.type === 0xffffffb3), false); check((await drain(pb)).some(item => item.type === 0xffffffb3), false);
    await event(pa, F.CHECKPOINT, simA, cpRevision, wireHash(cpText));
    check(server.room.players[0].checkpoint.revision, cpRevision);
    check((await drain(pa)).some(item => item.type === F.CHECKPOINT), true); await drain(pb);
    // Build an actual canonical transform triplet and prove idle divergence repair.
    await event(pa, 0xffffffa0, simA, f32(10) | f32(0) << 32n, 1n << 32n | f32(10));
    await event(pa, 0xffffffa1, simA, f32(0) | f32(1) << 32n, 1n << 32n | f32(0));
    await event(pa, 0xffffffa2, simA, 123, 1n << 32n);
    await event(pa, 0xffffffb2, simA, revision(1, 1), 20000); await drain(pa); await drain(pb);
    const reportId = revision(1, 500), report = wire(['TS3STATE1', simB, reportId, simA, generation, 1, 0, 100, 0, 100, 1, 0, 999, 1]);
    check((await upload(b, `state/${simB}-${reportId}.wire`, Buffer.from(report))).status, 201);
    await event(pb, F.STATE, simB, reportId, wireHash(report));
    const repairs = (await drain(pb)).filter(item => item.type === F.REPAIR); check(repairs.length, 1);
    const repairLog = fs.readFileSync(server.room.journal, 'utf8').trim().split('\n').map(JSON.parse).findLast(row => row.type === 'state-repair');
    check(repairLog.domains.includes('position'), true);
    check(repairLog.lastAdmissionOrder, server.room.latestAction.get(simA));
    const repaired = await http(`/rooms/test/artifacts/control/repair-${simA}-${repairs[0].actor}.wire`, {player: b}); check(repaired.status, 200);
    check(repaired.bytes.toString().includes('TS3REPAIR1'), true); check((await drain(pa)).some(item => item.type === F.REPAIR), false);
    async function reportFishing(counter, progress) {
      const id = revision(1, counter);
      const payload = wire(['TS3STATE1', simB, id, simA, generation, 1, 20000, 10, 0, 10, 1, 0, 999, 1, progress]);
      check((await upload(b, `state/${simB}-${id}.wire`, Buffer.from(payload))).status, 201);
      await event(pb, F.STATE, simB, id, wireHash(payload));
      return (await drain(pb)).filter(item => item.type === F.REPAIR);
    }
    const fishingRepairs = await reportFishing(501, replicaFishing);
    check(fishingRepairs.length, 1);
    const fishingPayload = await http(`/rooms/test/artifacts/control/repair-${simA}-${fishingRepairs[0].actor}.wire`, {player:b});
    check(wireTokens(fishingPayload.bytes.toString()), ['TS3FISHXP1',simA,fishingRepairs[0].actor,generation,'1',replicaFishing,ownerFishing]);
    check(await reportFishing(502, ownerFishing), [], 'equal points need no repeat repair');
    check(await reportFishing(503, '1:' + f32(1466.26685)), [], 'different levels require separate evidence');
    const afterFishing = await makeCommand(a, 220, '1001');
    await proposal(pa, afterFishing); await drain(pa); await drain(pb);
    await done(pa, afterFishing); await done(pb, afterFishing); await drain(pa); await drain(pb);
    check(await reportFishing(504, replicaFishing), [], 'subsequent action invalidates earlier checkpoint for live XP repair');
    await event(pa, F.CHECKPOINT, simA, cpRevision, wireHash(cpText)); await drain(pa); await drain(pb);
    check(await reportFishing(505, replicaFishing), [], 'retransmitting an old confirmed checkpoint cannot refresh its action order');
    await event(pa, F.CLOCK, simA, 1, 10000); await new Promise(resolve => setTimeout(resolve, 1100)); await event(pa, F.CLOCK, simA, 2, 10011);
    check((await drain(pa)).some(item => item.type === F.CLOCK_REF && item.actor === '2'), true);
    check((await drain(pb)).some(item => item.type === F.CLOCK_REF), false);
    // Move to another lot after the immutable family and inventory checkpoint.
    await event(pa, 0xffffffa0, simA, f32(351) | f32(22) << 32n, 2n << 32n | f32(425));
    await event(pa, 0xffffffa1, simA, f32(1), 2n << 32n);
    await event(pa, 0xffffffa2, simA, 456, 2n << 32n);
    // A partial later sample cannot replace the last complete transform.
    await event(pa, 0xffffffa0, simA, f32(999), 3n << 32n | f32(999));
    const durablePose = JSON.parse(fs.readFileSync(path.join(storageDirectory, 'active-room.json'))).players[0].canonicalState;
    check(durablePose.position, {x: 351, y: 22, z: 425}, 'last complete arrival was persisted before graceful leave or clock flush');
    const badRevision = revision(1, 301), badText = wire(['TS3CHECK1', simA, 1, badRevision, `checkpoints/${simA}-${badRevision}.package`, generation, invManifest, invPackage, 20000, 10, 0, 10]);
    check((await upload(a, `checkpoints/${simA}-${badRevision}.wire`, Buffer.from(badText))).status, 201);
    const interrupted = await makeCommand(a, 302, simB);
    const waitingOnDepartingSim = await makeCommand(b, 303, simA);
    await proposal(pa, interrupted); await drain(pa); await drain(pb);
    await proposal(pb, waitingOnDepartingSim);
    await event(pa, F.LIFECYCLE, simA, interrupted.id, (1n << 32n) | 4n);
    // Leave the client's cancellation unread. The relay discards it along
    // with the old owner's other queued frames when that socket closes.
    await expectClose(pa, `EVENT ${pa.session} ${pa.sequence++} ${F.CHECKPOINT} ${simA} ${badRevision} ${wireHash(badText)}`);
    check(server.room.players[0].checkpoint.revision, cpRevision, 'partial snapshot cannot overwrite confirmed checkpoint');
    const departure = await drain(pb);
    const stop = departure.findIndex(item => item.type === F.LIFECYCLE && item.actor === interrupted.id &&
      item.source === '0-0' && item.target === '3');
    check(stop >= 0 && stop < departure.findIndex(item => item.type === 0xffffffad), true, 'server stop arrives before departing actor removal');
    check(departure.some(item => item.type === F.FINAL && item.actor === waitingOnDepartingSim.id), true, 'a queued interaction with the departing Sim is finalized');
    check(departure.some(item => item.type === F.FINAL && item.actor === interrupted.id), false, 'active claims wait for the survivor');
    const staleTarget = await makeCommand(b, 304, simA);
    await proposal(pb, staleTarget);
    const rejectedTarget = await drain(pb);
    check(rejectedTarget.some(item => item.type === F.COMMAND && item.actor === staleTarget.id), false);
    check(rejectedTarget.some(item => item.type === F.FINAL && item.actor === staleTarget.id), true);
    await done(pb, interrupted);
    check(server.coordinator.resources.size, 0);

    const resumedResponse = await join('Alice', {resumeKey: a.resumeKey}), a2 = resumedResponse.json;
    check(resumedResponse.status, 201); check(a2.slot, a.slot); check(a2.playerId, a.playerId); check(a2.incarnation, 2); check(a2.restoring, true);
    check(a2.resumeKey === a.resumeKey, false); check(a2.token === a.token, false); check(a2.checkpoint.familyKey, cpFamily);
    check(a2.checkpoint.position, {x: 351, y: 22, z: 425}); check(a2.checkpoint.forward, {x: 1, y: 0, z: 0});
    check(a2.checkpoint.lot, '456');
    check((await http('/rooms/test/world/manifest', {player: a})).status, 401);
    check((await http('/rooms/test/artifacts/' + cpFamily, {player: a2})).bytes.equals(family), true);
    const resumeFrames = await drain(pb), returnIndex = resumeFrames.findIndex(item => item.type === F.REJOIN);
    check(resumeFrames[returnIndex].actor, '2');
    check(resumeFrames.slice(0, returnIndex).some(item => item.type === F.FINAL && item.actor === interrupted.id), true,
      'fast rejoin preserves finalization for the previous incarnation');
    const pa2 = await connect(addresses.event.port, a2).start(); sockets.push(pa2.socket);
    check((await drain(pa2)).some(item => item.type === F.COMMAND), false, 'resume must never replay old commands');
    check((await upload(a2, `actions/${simA}-${revision(1, 999)}.wire`, Buffer.from(command('1000')))).status, 403);
    check((await upload(a2, 'player-1-2.package', family)).status, 201); await event(pa2, 0xffffffd0, simA, 1, 2); await drain(pa2); await drain(pb);
    const early = await makeCommand(a2, 1, '9000'); await proposal(pa2, early);
    check((await drain(pa2)).some(item => item.type === F.LIFECYCLE && item.target === '3'), true); await drain(pb);
    await event(pa2, F.READY, simA, 2, cpRevision); await drain(pa2); await drain(pb);
    const recoveredCommand = await makeCommand(a2, 2, '9000'); await proposal(pa2, recoveredCommand);
    check((await drain(pa2)).some(item => item.type === F.COMMAND && item.actor === recoveredCommand.id), true); await drain(pb);
    await done(pa2, recoveredCommand); await done(pb, recoveredCommand); await drain(pa2); await drain(pb);
    check(server.coordinator.resources.size, 0);
    const metadata = fs.readFileSync(path.join(storageDirectory, 'active-room.json'), 'utf8');
    await event(pa2, 0xffffffcb, simA, 7100, 123);
    check((await drain(pb)).some(item => item.type === 0xffffffcb && item.actor === '7100' && item.target === '123'), true, 'home lamp change reaches the other game');
    check(metadata.includes(a2.resumeKey) || metadata.includes(a2.token), false, 'persistent metadata must not contain plaintext credentials');
    const participantLeaves = await makeCommand(b, 305, simA);
    await proposal(pb, participantLeaves); await drain(pa2); await drain(pb);
    check((await http('/rooms/test/leave', {method: 'POST', player: a2})).status, 200);
    const gracefulDeparture = await drain(pb);
    check(gracefulDeparture.some(item => item.type === F.LIFECYCLE && item.actor === participantLeaves.id &&
      item.source === '0-0' && item.target === '3'), true, 'leaving as the target cancels the surviving author’s action');
    check(server.coordinator.resources.size, 2);
    await done(pb, participantLeaves);
    check((await drain(pb)).some(item => item.type === F.FINAL && item.actor === participantLeaves.id), true);
    check(server.coordinator.resources.size, 0);
    for (const socket of sockets) socket.destroy(); await server.close();
    server = createNetworkServer(options); addresses = await server.listen(); base = `http://127.0.0.1:${addresses.http.port}`;
    const afterRestart = (await join('Alice', {resumeKey: a2.resumeKey})).json;
    check(afterRestart.incarnation, 3); check(afterRestart.playerId, a.playerId); check(afterRestart.sessionId, a.sessionId);
    check(afterRestart.checkpoint.position, a2.checkpoint.position, 'a second interruption during recovery preserves the last full transform across server restart');
    check(afterRestart.checkpoint.forward, a2.checkpoint.forward);
    check(afterRestart.checkpoint.lot, a2.checkpoint.lot);
    const lampReader = await connect(addresses.event.port, afterRestart).start(); sockets.push(lampReader.socket);
    check((await drain(lampReader)).some(item => item.type === 0xffffffcb && item.actor === '7100' && item.target === '123'), true, 'exact home lamp replays after a server restart');
    check(afterRestart.checkpoint.revision, cpRevision); check((await http('/rooms/test/artifacts/' + cpFamily, {player: afterRestart})).bytes.equals(family), true);
    check((await join('New world', {fresh: true})).status, 409, 'pending resumed reservation protects room from accidental reset');
    check((await http('/rooms/test/leave', {method: 'POST', player: afterRestart})).status, 200);
    const fresh = (await join('New world', {fresh: true})).json; check(fresh.sessionId === a.sessionId, false); check(fresh.incarnation, 1);
    const neverSpawned = (await join('New world', {resumeKey: fresh.resumeKey})).json;
    check(neverSpawned.restoring, false); check(neverSpawned.incarnation, 2); check(neverSpawned.playerId, fresh.playerId);
    check((await http('/rooms/test/leave', {method: 'POST', player: neverSpawned})).status, 200);
    for (const blocked of [0xfffffff1, 0xfffffff4, 0xffffffe0, 0xffffffe7, 0xfffffff0, 0xffffffd0, F.CLOCK_REF, F.REJOIN, F.FINAL, F.REPAIR]) {
      const malicious = (await join('Protocol safety', {fresh: true})).json, peer = await connect(addresses.event.port, malicious).start(); sockets.push(peer.socket); await drain(peer);
      const wrongSim = blocked === 0xfffffff0 || blocked === 0xffffffd0 ? simB : simA;
      await expectClose(peer, `EVENT ${peer.session} 0 ${blocked} ${wrongSim} 2 1`);
      check(server.room.admitted.size, 0);
    }
    // A changed baseline must not silently replace recoverable room metadata.
    await server.close();
    const statePath = path.join(storageDirectory, 'active-room.json'), oldState = fs.readFileSync(statePath);
    fs.writeFileSync(path.join(worldDirectory, 'Meta.data'), 'different baseline');
    server = createNetworkServer(options); addresses = await server.listen(); base = `http://127.0.0.1:${addresses.http.port}`;
    check((await join('Accidental replacement')).status, 409);
    check(fs.readFileSync(statePath).equals(oldState), true, 'ordinary JOIN preserves incompatible metadata byte-for-byte');
    check((await join('Resume old state', {resumeKey: a2.resumeKey})).status, 409);
    check(fs.readFileSync(statePath).equals(oldState), true, 'failed resume cannot overwrite incompatible metadata');
    check((await join('Explicit new world', {fresh: true})).status, 201);
    const archived = fs.readdirSync(storageDirectory).filter(name => name.startsWith('active-room.incompatible-'));
    check(archived.length, 1); check(fs.readFileSync(path.join(storageDirectory, archived[0])).equals(oldState), true);
    check(JSON.parse(fs.readFileSync(statePath, 'utf8')).worldManifestHash === JSON.parse(oldState).worldManifestHash, false);
    console.log(`Server synchronization/recovery: ${checks} checks passed; atomic claims, replica drain, soft conflicts, idle repair, clock, durable checkpoints, incarnation resume and no action replay.`);
  } finally {
    for (const socket of sockets) socket.destroy(); await server.close();
    const resolved = path.resolve(temporary);
    if (path.dirname(resolved) !== path.resolve(os.tmpdir()) || !path.basename(resolved).startsWith('ts3-sync-recovery-')) throw Error('Unsafe cleanup target.');
    fs.rmSync(resolved, {recursive: true, force: true});
  }
}
run().catch(error => {console.error(error.stack); process.exitCode = 1;});
