const assert = require('node:assert/strict');
const net = require('node:net');
const {createRelay, PlayerSimBase, PlayerSpawnAnnouncement} = require('./event-relay');

async function connect(port, slot) {
  const socket = net.connect({host: '127.0.0.1', port});
  socket.setEncoding('utf8');
  const waiting = []; let buffer = '';
  socket.on('data', chunk => {
    buffer += chunk;
    while (buffer.includes('\n')) {
      const end = buffer.indexOf('\n'), line = buffer.slice(0, end);
      buffer = buffer.slice(end + 1);
      const next = waiting.shift();
      if (next) next(line);
    }
  });
  await new Promise((resolve, reject) => {socket.once('connect', resolve); socket.once('error', reject);});
  const session = `${7000 + slot}-1`;
  const request = line => new Promise(resolve => {waiting.push(resolve); socket.write(line + '\n');});
  assert.equal(await request(`HELLO ${session} test`), 'WELCOME');
  return {socket, session, sim: String(PlayerSimBase + BigInt(slot)), slot, sequence: 0, request};
}

async function main() {
  const relay = createRelay({port: 0, queueLimit: 2, authoritativePositions: true,
    authority: {authenticate: session => ({slot: Number(session.split('-')[0]) - 7000, incarnation: 0}),
      validateEvent: () => ({}), replay: () => []}});
  const {port} = await relay.listen();
  let owner, replica;
  const send = async (peer, type, sim, actor, target) => {
    const sequence = peer.sequence++;
    const event = `EVENT ${peer.session} ${sequence} ${type} ${sim} ${actor} ${target}`;
    assert.equal(await peer.request(event), `ACK ${peer.session} ${sequence}`);
    return event;
  };
  const receive = async (peer, event) => {
    assert.equal(await peer.request('POLL'), event.replace('EVENT ', 'MSG '));
    const [, session, sequence] = event.split(' ');
    assert.equal(await peer.request(`DELACK ${session} ${sequence}`), 'DELIVERED');
  };
  try {
    owner = await connect(port, 1); replica = await connect(port, 2);
    await receive(replica, await send(owner, PlayerSpawnAnnouncement, owner.sim, 1, 0));
    await receive(owner, await send(replica, PlayerSpawnAnnouncement, replica.sim, 2, 0));
    const first = await send(owner, 0xffffffa7, owner.sim, 77, 0x000000013f800000n);
    const firstFinish = await send(owner, 0xffffffa8, owner.sim, 0, 0x3f80000000000000n);
    assert.equal(await replica.request('POLL'), first.replace('EVENT ', 'MSG '));
    for (let index = 2; index <= 40; ++index) {
      await send(owner, 0xffffffa7, owner.sim, 77, (BigInt(index) << 32n) | 0x3f800000n);
      await send(owner, 0xffffffa8, owner.sim, 0, 0x3f80000000000000n);
    }
    assert.equal(relay.peers.get(replica.session).queue.length, 2);
    const [, session, sequence] = first.split(' ');
    assert.equal(await replica.request(`DELACK ${session} ${sequence}`), 'DELIVERED');
    await receive(replica, firstFinish);
    assert.equal(await replica.request('POLL'), 'NONE');
    const latest = await send(owner, 0xffffffa7, owner.sim, 77, 0x000000293f800000n);
    const latestFinish = await send(owner, 0xffffffa8, owner.sim, 0, 0x3f80000000000000n);
    await receive(replica, latest); await receive(replica, latestFinish);
    const offered = await send(owner, 0xffffffa7, owner.sim, 77, 0x0000002a3f800000n);
    const offeredFinish = await send(owner, 0xffffffa8, owner.sim, 0, 0x3f80000000000000n);
    assert.equal(await replica.request('POLL'), offered.replace('EVENT ', 'MSG '));
    for (let index = 43; index <= 60; ++index) {
      await send(owner, 0xffffffa7, owner.sim, 77, (BigInt(index) << 32n) | 0x3f800000n);
      await send(owner, 0xffffffa8, owner.sim, 0, 0x3f80000000000000n);
    }
    const control1 = await send(owner, 0xffffffbc, owner.sim, 77, replica.sim);
    const control2 = await send(owner, 0xffffffbc, owner.sim, 77, replica.sim);
    const stopSequence = owner.sequence;
    const stop = `EVENT ${owner.session} ${stopSequence} ${0xffffffa7} ${owner.sim} 77 0`;
    assert.equal(await owner.request(stop), 'BUSY', 'a full critical queue backpressures terminal A7');
    assert.equal(relay.peers.get(replica.session).critical.length, 2, 'terminal A7 was not silently dropped');
    assert.equal(relay.peers.get(replica.session).queue.length, 2, 'offered pose stays available for acknowledgement');
    const [, offeredSession, offeredSequence] = offered.split(' ');
    assert.equal(await replica.request(`DELACK ${offeredSession} ${offeredSequence}`), 'DELIVERED');
    await receive(replica, control1);
    assert.equal(await owner.request(stop), `ACK ${owner.session} ${stopSequence}`, 'terminal A7 retries in sequence');
    owner.sequence++;
    await receive(replica, control2);
    await receive(replica, stop);
    await receive(replica, offeredFinish);
    assert.equal(await replica.request('POLL'), 'NONE');
    assert.equal(owner.socket.destroyed, false, 'a full replica queue cannot disconnect the driver');
    const hitStart = await send(owner, 0xffffffd1, owner.sim, 77, replica.sim);
    const hitFinish = await send(owner, 0xffffffd2, owner.sim, 88, 0x00000001012c0000n);
    assert.equal(relay.peers.get(replica.session).queue.length, 2, 'both contact frames remain queued');
    const nextSequence = owner.sequence;
    const nextHit = `EVENT ${owner.session} ${nextSequence} ${0xffffffd1} ${owner.sim} 77 ${replica.sim}`;
    assert.equal(await owner.request(nextHit), 'BUSY', 'full contact queue backpressures the sender');
    await receive(replica, hitStart);
    assert.equal(await owner.request(nextHit), `ACK ${owner.session} ${nextSequence}`, 'contact retries with its original sequence');
    owner.sequence++;
    await receive(replica, hitFinish);
    await receive(replica, nextHit);
    assert.equal(await replica.request('POLL'), 'NONE', 'contact frames are neither coalesced nor dropped');
    console.log('Drive relay pressure: offered pair preserved, saturated updates dropped atomically, terminal stop delivered ahead of stale pose');
  } finally {
    owner?.socket.destroy(); replica?.socket.destroy();
    await new Promise(resolve => relay.server.close(resolve));
  }
}
main().catch(error => {console.error(error); process.exitCode = 1;});
