const net = require('node:net');
const assert = require('node:assert/strict');
const {createRelay, PlayerSimBase, PlayerSpawnAnnouncement, PlayerDisconnected} = require('./event-relay');

async function connect(port, slot) {
  const socket = net.connect({host: '127.0.0.1', port});
  socket.setEncoding('utf8');
  let buffer = ''; const waiting = [];
  socket.on('data', chunk => {
    buffer += chunk;
    while (buffer.includes('\n')) {
      const index = buffer.indexOf('\n'), line = buffer.slice(0, index);
      buffer = buffer.slice(index + 1);
      const resolve = waiting.shift();
      if (!resolve) throw Error('Unsolicited relay response: ' + line);
      resolve(line);
    }
  });
  await new Promise((resolve, reject) => {socket.once('connect', resolve); socket.once('error', reject);});
  const session = `${1800 + slot}-1`;
  const request = line => new Promise(resolve => {waiting.push(resolve); socket.write(line + '\n');});
  assert.equal(await request(`HELLO ${session}`), 'WELCOME');
  return {socket, request, slot, session, sim: String(PlayerSimBase + BigInt(slot)), sequence: 0};
}

async function run() {
  const relay = createRelay({port: 0, authoritativePositions: true});
  const {port} = await relay.listen(); const peers = [];
  const receive = async (peer, event) => {
    assert.equal(await peer.request('POLL'), event.replace('EVENT ', 'MSG '));
    const [, session, sequence] = event.split(' ');
    assert.equal(await peer.request(`DELACK ${session} ${sequence}`), 'DELIVERED');
  };
  const send = async (peer, type, sim, actor, target) => {
    const sequence = peer.sequence++;
    const event = `EVENT ${peer.session} ${sequence} ${type} ${sim} ${actor} ${target}`;
    assert.equal(await peer.request(event), `ACK ${peer.session} ${sequence}`);
    return event;
  };
  const fanout = async (source, event) => {
    for (const peer of peers) if (peer !== source && !peer.socket.destroyed) await receive(peer, event);
    assert.equal(await source.request('POLL'), 'NONE');
  };
  const reject = async (peer, line) => {
    await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(Error('Invalid owned frame was not rejected')), 2000);
      peer.socket.once('close', () => {clearTimeout(timer); resolve();});
      peer.socket.write(line + '\n');
    });
  };
  const departure = async (peer, sim) => {
    const fields = (await peer.request('POLL')).split(' ');
    assert.deepEqual([fields[0], fields[1], fields[3], fields[4]], ['MSG', '0-0', String(PlayerDisconnected), sim]);
    assert.equal(await peer.request(`DELACK ${fields[1]} ${fields[2]}`), 'DELIVERED');
  };
  try {
    for (let slot = 1; slot <= 3; ++slot) peers.push(await connect(port, slot));
    const announcements = [];
    for (const peer of peers) {
      const event = await send(peer, PlayerSpawnAnnouncement, peer.sim, peer.slot, 0);
      announcements.push(event); await fanout(peer, event);
    }
    const [host, guest, observer] = peers;
    const offeredStart = await send(host, 0xffffffa7, host.sim, 77, 0x000000003f800000n);
    await send(host, 0xffffffa8, host.sim, 0, 0x3f80000000000000n);
    assert.equal(await guest.request('POLL'), offeredStart.replace('EVENT ', 'MSG '));
    let latestStart, latestFinish;
    for (let sequence = 1; sequence <= 40; ++sequence) {
      latestStart = await send(host, 0xffffffa7, host.sim, 77, (BigInt(sequence) << 32n) | 0x3f800000n);
      latestFinish = await send(host, 0xffffffa8, host.sim, 0, 0x3f80000000000000n);
    }
    for (const peer of [guest, observer]) {
      assert.equal(relay.peers.get(peer.session).queue.length, peer === guest ? 3 : 2,
        'drive backlog retains only the offered frame and latest transform');
      if (peer === guest) {
        const [, session, sequence] = offeredStart.split(' ');
        assert.equal(await guest.request(`DELACK ${session} ${sequence}`), 'DELIVERED');
      }
      await receive(peer, latestStart); await receive(peer, latestFinish);
      assert.equal(await peer.request('POLL'), 'NONE');
    }
    const hostInventory = await send(host, 0xffffffa3, host.sim, 1, 18446744073709551615n);
    await fanout(host, hostInventory);
    const guestInventory = await send(guest, 0xffffffa3, guest.sim, 5, 42);
    await fanout(guest, guestInventory);
    // All command owners can send travel/RNG before b0. Callback execution can
    // precede the pump that delivers the immutable initial interaction payload.
    for (const owner of peers) {
      for (const [type, actor, target] of [
        [0xffffffa6, 77, 0xffffffffffffffffn],
        [0xffffffa7, 77, 0x000000013f800000n],
        [0xffffffa8, 0x0000000000000000n, 0x3f80000000000000n],
        [0xffffffa9, 77, 0xe11309d5156488a1n],
        [0xffffffaa, 77, 1],
        [0xffffffab, 77, 0x3fe0000000000000n],
        [0xffffffac, 9, 0xf123456789abcdefn],
        [0xffffffae, 77, 1],
        [0xffffffaf, 77, (1n << 32n) | 7500n],
        [0xffffffbc, 77, host.sim],
        [0xffffffbd, 77, 1],
        [0xffffffbe, 77, 0],
        [0xffffffbf, 77, 3],
      ]) await fanout(owner, await send(owner, type, owner.sim, actor, target));
    }
    const late = await connect(port, 4); peers.push(late);
    for (const event of [announcements[0], hostInventory, announcements[1], guestInventory, announcements[2]]) await receive(late, event);
    assert.equal(await late.request('POLL'), 'NONE', 'late join does not replay expired travel or RNG');
    assert.equal(relay.peers.get(late.session).replay.length, 0);
    const registration = await send(late, PlayerSpawnAnnouncement, late.sim, late.slot, 0);
    await fanout(late, registration);
    // Same generation/bytes is a valid announcement retry.
    await fanout(guest, await send(guest, 0xffffffa3, guest.sim, 5, 42));
    await fanout(guest, await send(guest, 0xffffffa3, guest.sim, 6, 43));
    await reject(late, `EVENT ${late.session} ${late.sequence} 4294967206 ${host.sim} 77 1`);
    for (const peer of [host, guest, observer]) await departure(peer, late.sim);
    assert.equal(await host.request('POLL'), 'NONE', 'forged travel has no recipients');
    // Generation cannot regress, including after a periodic repeated announce.
    await reject(guest, `EVENT ${guest.session} ${guest.sequence} 4294967203 ${guest.sim} 5 42`);
    assert.equal(relay.playerOwners.has(guest.sim), false);
    for (const peer of [host, observer]) await departure(peer, guest.sim);
    // A conflicting checksum cannot reuse a generation, even with leading zeros.
    await reject(host, `EVENT ${host.session} ${host.sequence} 4294967203 ${host.sim} 0001 7`);
    assert.equal(relay.playerOwners.has(host.sim), false);
    await departure(observer, host.sim);
    assert.equal(await observer.request('POLL'), 'NONE');
    console.log('Owner sync: inventory revisions/replay, drive pose fanout, pre-command travel/RNG/event fanout, 64-bit integrity, no echo, stale/conflicting generations and impersonation verified');
  } finally {
    for (const peer of peers) peer.socket.destroy();
    await new Promise(resolve => relay.server.close(resolve));
  }
}
run().catch(error => {console.error(error); process.exitCode = 1;});
