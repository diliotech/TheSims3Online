const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const {createNetworkServer, F} = require('./network-server');
const {wireHash, sha256} = require('./network-artifact-store');
const {deriveClaims} = require('./server-wire-claims');

const BASE = 0x5453335000000000n;
const simA = String(BASE + 1n), simB = String(BASE + 2n);
const wire = values => values.map(value => {value = String(value); return `${value.length}:${value}`;}).join('');
const revision = count => String((1n << 32n) | BigInt(count));
const floatBits = value => {const bytes = Buffer.alloc(4); bytes.writeFloatLE(value); return BigInt(bytes.readUInt32LE());};
const contact = (counter, strength = 300, angle = 0, sourceYaw = 0, targetYaw = 0) =>
  (BigInt(counter) << 32n) |
  (BigInt(strength | ((targetYaw & 15) << 12)) << 16n) |
  BigInt(angle | ((sourceYaw & 15) << 12));
const compatibility = Object.fromEntries(['game', 'mod', 'bridge', 'overlay', 'content'].map(key => [key, sha256(key)]));
let checks = 0;
function check(actual, expected, label) {assert.deepEqual(actual, expected, label); ++checks;}
function command(sim) {
  return wire(['TS3IW4', 'Definition', wire(['Definition', '0']),
    'TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+ManualDrive',
    'game', sim, 'Sim', ...Array(7).fill('null'), 'bool', '0', '0']);
}
async function connect(port, player) {
  const socket = net.connect({host: '127.0.0.1', port}); socket.setEncoding('utf8');
  const lines = [], waiters = []; let buffer = '';
  socket.on('error', () => {});
  socket.on('data', chunk => {
    buffer += chunk;
    while (buffer.includes('\n')) {
      const end = buffer.indexOf('\n'), line = buffer.slice(0, end); buffer = buffer.slice(end + 1);
      const next = waiters.shift(); if (next) next(line); else lines.push(line);
    }
  });
  const session = `${player.playerId}-${player.connectionNonce}`;
  const next = () => lines.length ? Promise.resolve(lines.shift()) : new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(Error('relay response timeout')), 3000);
    waiters.push(line => {clearTimeout(timer); resolve(line);});
  });
  const peer = {socket, session, sequence: 0,
    request(line) {socket.write(line + '\n'); return next().catch(error => {
      throw new Error(error.message + ' after ' + line.split(' ').slice(0, 4).join(' '));
    });},
    async send(type, sim, actor, target) {
      const sequence = this.sequence++;
      check(await this.request(`EVENT ${session} ${sequence} ${type} ${sim} ${actor} ${target}`),
        `ACK ${session} ${sequence}`, 'event acknowledged');
    },
    async drain() {
      const events = [];
      for (let i = 0; i < 40; ++i) {
        const line = await this.request('POLL'); if (line === 'NONE') return events;
        const [, source, sequence, type, sim, actor, target] = line.split(' ');
        events.push({type: Number(type), sim, actor, target});
        check(await this.request(`DELACK ${source} ${sequence}`), 'DELIVERED', 'delivery acknowledged');
      }
      throw Error('unbounded relay queue');
    },
  };
  await new Promise((resolve, reject) => {socket.once('connect', resolve); socket.once('error', reject);});
  check(await peer.request(`HELLO ${session} ${player.token}`), 'WELCOME', 'relay greeting');
  return peer;
}
async function run() {
  const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-drive-contact-'));
  const worldDirectory = path.join(temporary, 'World.sims3'); fs.mkdirSync(worldDirectory);
  fs.writeFileSync(path.join(worldDirectory, 'Meta.data'), 'world');
  const server = createNetworkServer({httpPort: 0, eventPort: 0, chatPort: 0, worldDirectory,
    storageDirectory: path.join(temporary, 'server'), compatibility});
  const peers = [];
  try {
    const addresses = await server.listen(), base = `http://127.0.0.1:${addresses.http.port}`;
    async function http(route, {method = 'GET', player, data, bytes} = {}) {
      const response = await fetch(base + route, {method,
        headers: {...(player ? {Authorization: `Bearer ${player.token}`} : {}),
          ...(data ? {'Content-Type': 'application/json'} : {}),
          ...(bytes ? {'X-Content-SHA256': sha256(bytes)} : {})},
        body: data ? JSON.stringify(data) : bytes});
      return {status: response.status, json: response.headers.get('content-type')?.includes('application/json') ? await response.json() : null};
    }
    const join = async name => (await http('/rooms/test/join', {method: 'POST', data: {name, compatibility}})).json;
    const a = await join('Alice'), b = await join('Bob');
    const pa = await connect(addresses.event.port, a), pb = await connect(addresses.event.port, b);
    peers.push(pa, pb); await pa.drain(); await pb.drain();
    for (const [player, peer, sim] of [[a, pa, simA], [b, pb, simB]]) {
      const bytes = Buffer.from('family');
      check((await http(`/rooms/test/artifacts/player-${player.slot}-1.package`, {method: 'PUT', player, bytes})).status, 201, 'spawn artifact');
      await peer.send(0xffffffd0, sim, player.slot, 1);
      await peer.send(F.READY, sim, 1, 0);
    }
    await pa.drain(); await pb.drain();
    async function drive(player, peer, sim, count, incarnation = 1) {
      const id = String((BigInt(incarnation) << 32n) | BigInt(count));
      const body = command(sim), checksum = wireHash(body);
      const claims = [...deriveClaims(body, sim)];
      for (const [suffix, bytes] of [['wire', body], ['claims', wire(['TS3CLAIM1', sim, id, checksum, claims.length, ...claims])]])
        check((await http(`/rooms/test/artifacts/actions/${sim}-${id}.${suffix}`, {method: 'PUT', player, bytes: Buffer.from(bytes)})).status, 201, 'drive artifact');
      await peer.send(F.COMMAND, sim, id, checksum);
      return id;
    }
    async function pose(peer, sim, id, x, y, z, sequence, presentation = 1) {
      await peer.send(0xffffffa7, sim, id, (BigInt(sequence) << 32n) | floatBits(x));
      await peer.send(0xffffffa8, sim, (floatBits(z) << 32n) | floatBits(y), floatBits(presentation));
    }
    async function park(peer, sim, id, revisionNumber, x, y, z, heading = 0) {
      await peer.send(0xffffffd3, sim, id, (BigInt(revisionNumber) << 32n) | floatBits(x));
      await peer.send(0xffffffd4, sim, (floatBits(z) << 32n) | floatBits(y),
        (floatBits(Math.sin(heading)) << 32n) | floatBits(Math.cos(heading)));
    }
    // Simulate the target already having a newer incarnation. The source of
    // D2 is still B, but its actor carries A's full action id, not B's epoch.
    server.room.players.find(player => player.sim === simB).incarnation = 2;
    const driveA = await drive(a, pa, simA, 100), driveB = await drive(b, pb, simB, 100, 2);
    check((await pa.drain()).filter(item => item.type === F.COMMAND).length, 2, 'both drives admitted on A');
    check((await pb.drain()).filter(item => item.type === F.COMMAND).length, 2, 'both drives admitted on B');
    const steeringAndLoad = 1.1 + (25 * 16 + 12) / 2048;
    await pose(pa, simA, driveA, 100, 40, 100, 1, steeringAndLoad);
    await pose(pb, simB, driveB, 104, 40, 100, 1);
    await pa.drain();
    check((await pb.drain()).find(item => item.type === 0xffffffa8 && item.sim === simA)?.target,
      String(floatBits(steeringAndLoad)), 'steering and engine load are preserved by the pose relay');
    // The higher slot moving into a stopped lower-slot car must be accepted.
    await pb.send(0xffffffd1, simB, driveB, simA);
    const signedContact = contact(1, 300, 0, 3, -4);
    await pb.send(0xffffffd2, simB, driveA, signedContact);
    const contactA = (await pa.drain()).filter(item => item.type === 0xffffffd1 || item.type === 0xffffffd2);
    check(contactA.map(item => item.type),
      [0xffffffd1, 0xffffffd2], 'ordered contact reaches target owner');
    check(contactA[1].target, String(signedContact), 'signed yaw for both cars survives server echo');
    check((await pb.drain()).filter(item => item.type === 0xffffffd1 || item.type === 0xffffffd2).map(item => item.type),
      [0xffffffd1, 0xffffffd2], 'ordered contact echoed to initiator');
    await pb.send(0xffffffd1, simB, driveB, simA);
    await pb.send(0xffffffd2, simB, driveA, contact(1));
    check((await pa.drain()).filter(item => item.type === 0xffffffd2).length, 0, 'duplicate counter cannot apply twice');
    await pa.drain(); await pb.drain();
    await pb.send(0xffffffd1, simB, driveB, simA);
    await pb.send(0xffffffd2, simB, driveA, contact(2, 300, 0, 8, 0));
    check((await pa.drain()).filter(item => item.type === 0xffffffd2).length, 0, 'reserved source yaw rejects abusive contact');
    await pb.drain();
    await pb.send(0xffffffd1, simB, driveB, simA);
    await pb.send(0xffffffd2, simB, driveA, contact(2, 300, 0, 0, 8));
    check((await pa.drain()).filter(item => item.type === 0xffffffd2).length, 0, 'reserved target yaw rejects abusive contact');
    await pb.drain();
    await pb.send(0xffffffd1, simB, driveB, simA);
    await pb.send(0xffffffd2, simB, revision(101), contact(2));
    check((await pa.drain()).filter(item => item.type === 0xffffffd2).length, 0, 'wrong target action rejected');
    await pb.drain();
    await pose(pb, simB, driveB, 300, 40, 300, 2);
    await pa.drain(); await pb.drain();
    await pb.send(0xffffffd1, simB, driveB, simA);
    await pb.send(0xffffffd2, simB, driveA, contact(3));
    check((await pa.drain()).filter(item => item.type === 0xffffffd2).length, 0, 'distant cars cannot collide');
    await pb.drain();
    await pa.send(0xffffffa7, simA, driveA, 0);
    await pb.drain();
    await pb.send(0xffffffd1, simB, driveB, simA);
    check((await pa.drain()).filter(item => item.type === 0xffffffd1).length, 0, 'stopped target cannot start contact');
    await park(pa, simA, driveA, 1, 100, 40, 100);
    check((await pa.drain()).filter(item => item.type === 0xffffffd3 || item.type === 0xffffffd4).map(item => item.type),
      [0xffffffd3, 0xffffffd4], 'owner receives canonical parked pose');
    check((await pb.drain()).filter(item => item.type === 0xffffffd3 || item.type === 0xffffffd4).map(item => item.type),
      [0xffffffd3, 0xffffffd4], 'peer receives canonical parked pose');
    await pose(pb, simB, driveB, 104, 40, 100, 3);
    await pa.drain(); await pb.drain();
    await pb.send(0xffffffd5, simB, driveB, simA);
    const signedPush = contact(1, 20, 0, -3);
    await pb.send(0xffffffd6, simB, driveA, signedPush);
    const pushA = (await pa.drain()).filter(item => item.type === 0xffffffd5 || item.type === 0xffffffd6);
    check(pushA.map(item => item.type),
      [0xffffffd5, 0xffffffd6], 'parked owner receives push request');
    check(pushA[1].target, String(signedPush), 'signed parked target yaw survives server echo');
    check((await pb.drain()).filter(item => item.type === 0xffffffd5 || item.type === 0xffffffd6).map(item => item.type),
      [0xffffffd5, 0xffffffd6], 'push request echoes to moving owner');
    await park(pa, simA, driveA, 2, 100.1, 40, 100, 0.05);
    check((await pb.drain()).filter(item => item.type === 0xffffffd3 || item.type === 0xffffffd4).map(item => item.type),
      [0xffffffd3, 0xffffffd4], 'parked owner publishes partial displacement and modest yaw');
    await pa.drain();
    await pb.send(0xffffffd5, simB, driveB, simA);
    await pb.send(0xffffffd6, simB, driveA, contact(1, 20));
    check((await pa.drain()).filter(item => item.type === 0xffffffd6).length, 0, 'parked push counter is idempotent');
    await pb.drain();
    await pb.send(0xffffffd5, simB, driveB, simA);
    await pb.send(0xffffffd6, simB, driveA, contact(2, 20, 0, 8));
    check((await pa.drain()).filter(item => item.type === 0xffffffd6).length, 0, 'reserved parked yaw rejects abusive push');
    await pb.drain();
    await pb.send(0xffffffd5, simB, driveB, simA);
    await pb.send(0xffffffd6, simB, driveA, contact(2, 20, 0, 0, 1));
    check((await pa.drain()).filter(item => item.type === 0xffffffd6).length, 0, 'parked push reserves distance high nibble');
    await pb.drain();
    await pb.send(0xffffffd5, simB, driveB, simA);
    await pb.send(0xffffffd6, simB, driveA, contact(2, 20));
    check((await pa.drain()).filter(item => item.type === 0xffffffd6).length, 1, 'second push reaches parked owner');
    await pb.drain();
    await park(pa, simA, driveA, 3, 100.1, 40, 100, 0.25);
    check((await pb.drain()).filter(item => item.type === 0xffffffd4).length, 0, 'excess heading change rejected');
    await pa.drain();
    await park(pa, simA, driveA, 3, 100.1, 40, 100, 0.05);
    check((await pb.drain()).filter(item => item.type === 0xffffffd4).length, 1, 'blocked zero displacement accepted');
    await pa.drain();
    await pb.send(0xffffffd5, simB, driveB, simA);
    await pb.send(0xffffffd6, simB, revision(101), contact(2, 20));
    check((await pa.drain()).filter(item => item.type === 0xffffffd6).length, 0, 'old parked action cannot receive push');
    await pb.drain();
    // Native queue cancellation can finalize the action before its cleanup
    // publishes the final A7 and parked D3/D4. Keep that one generation only.
    await pb.send(F.LIFECYCLE, simB, driveB, (2n << 32n) | 3n);
    await pa.drain(); await pb.drain();
    await pa.send(F.DRAIN, simB, driveB, (1n << 32n) | 1n);
    await pb.send(F.DRAIN, simB, driveB, (2n << 32n) | 1n);
    await pa.drain(); await pb.drain();
    await pb.send(0xffffffa7, simB, driveB, 0);
    check((await pa.drain()).filter(item => item.type === 0xffffffa7 && item.target === '0').length,
      1, 'final drive stop survives earlier native cancellation and finalization');
    await pb.drain();
    await pb.send(0xffffffa7, simB, driveB, 0);
    check((await pa.drain()).filter(item => item.type === 0xffffffa7 && item.target === '0').length,
      0, 'duplicate final drive stop cannot reopen parked generation');
    await pb.drain();
    await park(pb, simB, driveB, 1, 104, 40, 100);
    check((await pa.drain()).filter(item => item.type === 0xffffffd3 || item.type === 0xffffffd4)
      .map(item => item.type), [0xffffffd3, 0xffffffd4],
      'parked pose from canceled and finalized action reaches other player');
    await pb.drain();
    await park(pb, simB, driveB, 1, 104, 40, 100);
    check((await pa.drain()).filter(item => item.type === 0xffffffd3 || item.type === 0xffffffd4).length,
      0, 'duplicate parked snapshot is rejected');
    await pb.drain();
    const driveBNext = await drive(b, pb, simB, 101, 2);
    check((await pa.drain()).filter(item => item.type === F.COMMAND && item.actor === driveBNext).length,
      1, 'next drive generation admitted after cancellation');
    await pb.drain();
    await pb.send(0xffffffa7, simB, driveB, 0);
    await park(pb, simB, driveB, 1, 104, 40, 100);
    check((await pa.drain()).filter(item => item.type === 0xffffffa7 || item.type === 0xffffffd3 ||
      item.type === 0xffffffd4).length, 0, 'old stop and parked snapshot cannot revive after next drive');
    await pb.drain();
    await pa.send(F.LIFECYCLE, simA, driveA, (1n << 32n) | 3n);
    await pa.drain(); await pb.drain();
    await pa.send(F.DRAIN, simA, driveA, (1n << 32n) | 1n);
    await pb.send(F.DRAIN, simA, driveA, (2n << 32n) | 1n);
    await pa.drain(); await pb.drain();
    const driveANext = await drive(a, pa, simA, 102, 1);
    await pa.drain(); await pb.drain();
    await pose(pa, simA, driveANext, 200, 40, 199, 1);
    await pose(pb, simB, driveBNext, 200, 40, 201, 1);
    await pa.send(0xffffffa7, simA, driveANext, 0);
    await pb.send(0xffffffa7, simB, driveBNext, 0);
    await pa.drain(); await pb.drain();
    await park(pb, simB, driveBNext, 0x80000001, 200, 40, 200);
    await park(pa, simA, driveANext, 0x80000001, 200, 40, 200);
    for (const peer of [pa, pb]) {
      const decisions = (await peer.drain()).filter(item => item.type === 0xffffffd3 || item.type === 0xffffffd4);
      check(decisions.map(item => item.type), [0xffffffd3, 0xffffffd4, 0xffffffd3, 0xffffffd4],
        'both players receive two complete ordered parking decisions');
      check(Number(BigInt(decisions[0].target) >> 32n), 0x80000001, 'first finished request gets the stall');
      check(Number(BigInt(decisions[2].target) >> 32n), 1, 'second request is denied the same stall');
      check(BigInt(decisions[3].actor) >> 32n, floatBits(199), 'denied request keeps its stopped position');
    }
    const rejected = new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(Error('spoofed contact was not rejected')), 3000);
      pb.socket.once('close', () => {clearTimeout(timer); resolve();});
    });
    pb.socket.write(`EVENT ${pb.session} ${pb.sequence++} ${0xffffffd1} ${simA} ${driveA} ${simB}\n`);
    await rejected;
    check(pb.socket.destroyed, true, 'other driver cannot publish a contact for this Sim');
    console.log(`Drive contact server: ${checks} assertions passed`);
  } finally {
    for (const peer of peers) peer.socket.destroy();
    await server.close();
    if (path.dirname(temporary) === os.tmpdir()) fs.rmSync(temporary, {recursive: true, force: true});
  }
}
run().catch(error => {console.error(error); process.exitCode = 1;});
