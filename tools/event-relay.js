const net = require('node:net');
const {LiveBuyPlacement} = require('./live-buy-placements');
const {LiveBuildWalls} = require('./live-build-walls');

const PlayerSpawnAnnouncement = 0xffffffd0;
const PositionSnapshot = 0xfffffff0;
const PlayerStateFrames = new Set([0xffffffa0, 0xffffffa1, 0xffffffa2]);
const ManualWalkPoseStart = 0xffffffda, ManualWalkPoseFinish = 0xffffffdb;
const OwnerSyncFrames = new Set([0xffffffa3, 0xffffffa6, 0xffffffa7, 0xffffffa8, 0xffffffa9, 0xffffffaa, 0xffffffab, 0xffffffac, 0xffffffae, 0xffffffaf, 0xffffffb2, 0xffffffb3, 0xffffffbc, 0xffffffbd, 0xffffffbe, 0xffffffbf, 0xffffffd1, 0xffffffd2, 0xffffffd3, 0xffffffd4, 0xffffffd5, 0xffffffd6, ManualWalkPoseStart, ManualWalkPoseFinish]);
const isManualWalkPose = event => event.eventType === ManualWalkPoseStart || event.eventType === ManualWalkPoseFinish;
const isManualWalkTerminal = event => isManualWalkPose(event) && (BigInt(event.target) >> 63n) === 1n;
const DrivePoseStart = 0xffffffa7;
const DrivePoseFinish = 0xffffffa8;
const PlayerSimBase = 0x5453335000000000n;
const PlayerDisconnected = 0xffffffad;
const ServerControlFrames = new Set([PlayerDisconnected, 0xffffffc2, 0xffffffc3, 0xffffffc4, 0xffffffc6]);
// These observer-era frames can construct/cancel actions or mutate the world
// without the rich command admission path. E6/F2 are diagnostic observations.
const LegacyExecutableFrames = new Set([0xfffffff1, 0xfffffff3, 0xfffffff4, 0xfffffff5, 0xfffffff6, 0xfffffff7,
  0xffffffe0, 0xffffffe1, 0xffffffe2, 0xffffffe3, 0xffffffe4, 0xffffffe5, 0xffffffe7]);

// Local-only test relay. Its state is intentionally in memory, not durable.
function createRelay({ port = 47637, host = '127.0.0.1', queueLimit = 1024, authoritativePositions = false, peerTimeoutMs = 5000, onEvent = () => {}, onConnection = () => {}, onReject = () => {}, authority = null } = {}) {
  const peers = new Map();
  // A player owns one of eight reserved logical Sim IDs, independently of who connected first.
  const playerOwners = new Map();
  const actionStates = new Map();
  const retiredSlots = new Set();
  let controlSequence = 0;
  let positionAuthority = null;
  function deliveryQueue(peer, event, session) {
    // The author needs its checkpoint echo before it can issue commands, and
    // needs its committed command echo before it can execute that command.
    // Keep both confirmations ahead of routine peer snapshots and journals.
    if (!authority) return peer.queue;
    if ((event.eventType === 0xffffffb0 || event.eventType === 0xffffffc7) && event.source === session)
      return peer.control;
    // A7 with target zero ends a drive. It must survive pose coalescing and
    // queue saturation, and keep its order among other action control frames.
    if (event.eventType === DrivePoseStart && event.target === '0') return peer.critical;
    if (isManualWalkTerminal(event)) return peer.critical;
    // A3 establishes the inventory generation consumed by B0. Keep these
    // frames and lifecycle B1 in sender order, ahead of routine observations.
    return event.eventType === LiveBuyPlacement || event.eventType === 0xffffffd8 ||
      event.eventType === 0xffffffa3 || event.eventType === 0xffffffb0 || event.eventType === 0xffffffb1 ||
      (event.eventType >= 0xffffffbc && event.eventType <= 0xffffffbf)
      ? peer.critical : peer.queue;
  }
  function enqueue(peer, event, session) {
    const queue = deliveryQueue(peer, event, session);
    if (queue.includes(event)) return;
    if (queue === peer.queue && (event.eventType === DrivePoseStart || event.eventType === DrivePoseFinish)) {
      // A transform is replaceable state. Keep at most the latest complete
      // A7/A8 pair, while preserving a frame already offered for DELACK.
      for (let index = queue.length - 1; index >= 0; --index)
        if (queue[index] !== peer.delivery?.item && queue[index].sim === event.sim &&
            (event.eventType === DrivePoseStart ?
              queue[index].eventType === DrivePoseStart || queue[index].eventType === DrivePoseFinish :
              queue[index].eventType === DrivePoseFinish)) queue.splice(index, 1);
    }
    if (queue === peer.queue && (event.eventType === 0xffffffa0 || event.eventType === 0xffffffb2 || event.eventType === 0xffffffc7)) {
      // Position snapshots, absolute funds and peer checkpoint notices
      // supersede older values for the same Sim. Preserve an offered frame until its
      // DELACK so the wire protocol remains consistent.
      for (let index = queue.length - 1; index >= 0; --index)
        if (queue[index] !== peer.delivery?.item && queue[index].sim === event.sim &&
            (event.eventType === 0xffffffa0 ? PlayerStateFrames.has(queue[index].eventType) : queue[index].eventType === event.eventType))
          queue.splice(index, 1);
    }
    if (queue === peer.control) queue.splice(peer.delivery?.queue === queue ? 1 : 0, 0, event);
    else queue.push(event);
  }
  function queueFullFor(peer, event, session) {
    const queue = deliveryQueue(peer, event, session);
    if (queue !== peer.queue || (event.eventType !== DrivePoseStart && event.eventType !== DrivePoseFinish))
      return queue.length >= queueLimit;
    const replaceable = queue.filter(item => item !== peer.delivery?.item && item.sim === event.sim &&
      (event.eventType === DrivePoseStart ?
        item.eventType === DrivePoseStart || item.eventType === DrivePoseFinish : item.eventType === DrivePoseFinish)).length;
    // Reserve a second slot for the A8 half of an ordinary A7 update.
    const needed = event.eventType === DrivePoseStart && event.target !== '0' ? 2 : 1;
    return queue.length - replaceable + needed > queueLimit;
  }
  function manualWalkQueuedPoses(peer, sim, terminal = false) {
    // DELACK for the first half can precede the managed client's consumption
    // by a full pump. Protect the matching second half until it is delivered.
    const offeredHeader = terminal ? undefined : peer.manualWalkOffered.get(sim);
    return peer.queue.filter(item => item !== peer.delivery?.item && item.sim === sim &&
      isManualWalkPose(item) && (BigInt(item.target) >> 32n) !== offeredHeader);
  }
  const server = net.createServer(socket => {
    socket.setEncoding('utf8');
    let buffer = '', session = null, closeReason = null, identity = null;
    const reject = (reason, fields) => {
      if (closeReason) return;
      closeReason = reason;
      onReject({time: new Date().toISOString(), session, reason, lastAcceptedSequence: peers.get(session)?.last ?? null, frame: fields ? fields.join(' ') : null});
      socket.destroy();
    };
    socket.setTimeout(peerTimeoutMs, () => reject('idle-timeout'));
    socket.on('error', () => {});
    socket.on('data', chunk => {
      buffer += chunk;
      if (buffer.length > 8192) return reject('line-buffer-overflow');
      while (buffer.includes('\n')) {
        const n = buffer.indexOf('\n');
        const fields = buffer.slice(0, n).split(' ');
        buffer = buffer.slice(n + 1);
        if (!session && fields.length === 1 && fields[0] === 'PING') {
          socket.end(`TS3-EVENT-RELAY/${authority ? (authority.version || 10) : 8}\n`);
        } else if (!session && fields.length === (authority ? 3 : 2) && fields[0] === 'HELLO' && /^\d+-\d+$/.test(fields[1]) && fields[1] !== '0-0') {
          if (authority) {
            identity = authority.authenticate(fields[1], fields[2]);
            if (!identity) return reject('authentication-failed');
          }
          session = fields[1];
          if (!authority && authoritativePositions && positionAuthority === null) positionAuthority = session;
          let peer = peers.get(session);
          if (!peer) {
            // At most 8 announcements + 8 positions + 8 inventories. Replay never re-enters onEvent or
            // grows the ordinary delivery queue beyond queueLimit.
            const replay = [...playerOwners.values()]
              .filter(owner => owner.session !== session)
              .flatMap(owner => [owner.announcement, owner.position, owner.inventory, owner.funds, owner.relationships].filter(Boolean));
            if (authority?.replay) replay.push(...authority.replay(session));
            peer = { queue: [], replay, control: [], critical: [], delivery: null, last: null, socket: null,
              skippedDrive: new Set(), manualWalkOffered: new Map() };
            peers.set(session, peer);
          }
          if (peer.socket && peer.socket !== socket) peer.socket.destroy();
          peer.socket = socket;
          socket.write('WELCOME\n');
          onConnection(session, true, identity);
        } else if (session && fields.length === 2 && fields[0] === 'PING' && /^\d{1,20}$/.test(fields[1])) {
          socket.write(`PONG ${fields[1]}\n`);
        } else if (session && fields[0] === 'EVENT' && fields.length === 7 && fields[1] === session && fields.slice(2).every(v => /^\d+$/.test(v))) {
          const seq = Number(fields[2]);
          if (!Number.isSafeInteger(seq) || seq < 0 || seq > 0xffffffff || Number(fields[3]) > 0xffffffff || fields.slice(4).some(v => BigInt(v) > 0xffffffffffffffffn)) return reject('invalid-numeric-event', fields);
          const peer = peers.get(session);
          if (peer.last === seq) { socket.write(`ACK ${session} ${seq}\n`); continue; }
          if (peer.last !== null && seq !== ((peer.last + 1) >>> 0)) return reject('sequence-gap', fields);
          const kind = Number(fields[3]);
          if (ServerControlFrames.has(kind)) return reject('client-control-frame', fields);
          if (!authority && kind === LiveBuildWalls) return reject('wall-authority-required', fields);
          if (!authority && (kind === ManualWalkPoseStart || kind === ManualWalkPoseFinish)) return reject('manual-walk-authority-required', fields);
          if (authority && LegacyExecutableFrames.has(kind)) return reject('legacy-executable-frame-disabled', fields);
          const simKey = BigInt(fields[4]).toString();
          const owner = playerOwners.get(simKey);
          if (authority && kind === PositionSnapshot && (!owner || owner.session !== session)) return reject('position-owner-mismatch', fields);
          const actionKey = `${simKey}:${fields[5]}`;
          let lifecycle = null;
          if (kind === 0xffffffb1) {
            const packed = BigInt(fields[6]);
            const status = Number(packed & 0xffffffffn), reporter = Number(packed >> 32n);
            const reporterOwner = playerOwners.get(String(PlayerSimBase + BigInt(reporter)));
            const action = actionStates.get(actionKey);
            if (status < 1 || status > 4 || !reporterOwner || reporterOwner.session !== session || !action) return reject('invalid-lifecycle-owner-or-action', fields);
            // A completed root can still own a live continuation on another
            // copy. An explicit user cancellation must stop that continuation,
            // even if completion was already acknowledged. Failure/cancel are
            // final; duplicate terminal frames never reopen an action.
            const mayAdvance = !action.terminal || (action.terminal === 2 && (status === 3 || status === 4));
            lifecycle = {status, action, allowed: mayAdvance && (status !== 2 || owner?.session === session)};
          }
          if (kind === PlayerSpawnAnnouncement) {
            const slot = BigInt(fields[5]);
            if (identity && Number(slot) !== identity.slot) return reject('assigned-slot-mismatch', fields);
            const pid = session.split('-')[0];
            const generation = identity?.incarnation === undefined ? 0n : BigInt(identity.incarnation);
            if (slot < 1n || slot > 8n || BigInt(fields[4]) !== PlayerSimBase + slot || BigInt(fields[6]) !== generation) return reject('invalid-spawn', fields);
            if (retiredSlots.has(simKey)) return reject('retired-slot', fields);
            if (owner && owner.session !== session && owner.pid !== pid && peers.get(owner.session)?.socket) return reject('slot-owned', fields);
            if ([...playerOwners.entries()].some(([id, registered]) => registered.session === session && id !== simKey)) return reject('session-owns-another-slot', fields);
          }
          if (kind === 0xffffffb0 && (!owner || owner.session !== session)) return reject(owner ? 'command-owner-mismatch' : 'command-owner-unregistered', fields);
          if (PlayerStateFrames.has(kind) && (!owner || owner.session !== session)) return reject(owner ? 'state-owner-mismatch' : 'state-owner-unregistered', fields);
          if (OwnerSyncFrames.has(kind) && (!owner || owner.session !== session)) return reject(owner ? 'owner-sync-mismatch' : 'owner-sync-unregistered', fields);
          if (!authority && kind === 0xffffffb3 && BigInt(simKey) !== PlayerSimBase + 1n) return reject('relationship-owner', fields);
          const snapshotName = kind === 0xffffffa3 ? 'inventory' : kind === 0xffffffb2 ? 'funds' : kind === 0xffffffb3 && !authority ? 'relationships' : null;
          if (snapshotName) {
            const generation = BigInt(fields[5]), previous = owner?.[snapshotName];
            if (generation === 0n || (previous && generation < BigInt(previous.actor)) ||
                (previous && generation === BigInt(previous.actor) && BigInt(fields[6]) !== BigInt(previous.target))) return reject('invalid-snapshot-revision', fields);
          }
          const interaction = [0xffffffb0, 0xfffffff1, 0xfffffff3, 0xfffffff4, 0xfffffff5, 0xfffffff6, 0xfffffff7, 0xffffffe0, 0xffffffe1, 0xffffffe2, 0xffffffe3, 0xffffffe4, 0xffffffe5, 0xffffffe7].includes(kind);
          let route = lifecycle ? lifecycle.allowed : (!authoritativePositions || kind === 2 || interaction || (authority && kind === 0xfffffff2) || PlayerStateFrames.has(kind) || OwnerSyncFrames.has(kind) || kind === PlayerSpawnAnnouncement || (kind === PositionSnapshot && session === (owner ? owner.session : !authority ? positionAuthority : null)));
          const event = { source: session, sequence: seq, eventType: kind, sim: fields[4], actor: fields[5], target: fields[6] };
          let decision = {};
          if (authority) {
            try { decision = authority.validateEvent({event, identity, owner, actionStates, playerOwners}) || {}; }
            catch { return reject('authority-validation-error', fields); }
            if (decision.error) return reject(decision.error, fields);
            if (typeof decision.route === 'boolean') route = decision.route;
          }
          // Keep acquired backlog for reconnects, but do not accumulate new work
          // for offline sessions: abandoned sessions must not stall live players.
          const candidates = route ? [...peers.entries()].filter(([id, target]) => (id !== session || decision.echo) && target.socket && !target.socket.destroyed) : [];
          const drivePose = (kind === DrivePoseStart && event.target !== '0') || kind === DrivePoseFinish;
          const delivery = decision.delivery || [event];
          const walkPose = kind === ManualWalkPoseFinish && !isManualWalkTerminal(event);
          // Transforms are disposable: an overloaded spectator can catch the
          // next pose. Other frames still use BUSY to protect ordered state.
          const targets = drivePose ? candidates.filter(([id, target]) => {
            if (kind === DrivePoseFinish && target.skippedDrive.has(event.sim)) {
              target.skippedDrive.delete(event.sim); return false;
            }
            if (queueFullFor(target, event, id)) {
              if (kind === DrivePoseStart) target.skippedDrive.add(event.sim);
              return false;
            }
            if (kind === DrivePoseStart) target.skippedDrive.delete(event.sim);
            return true;
          }) : walkPose ? candidates.filter(([, target]) =>
            target.queue.length - manualWalkQueuedPoses(target, event.sim).length + delivery.length <= queueLimit) : candidates;
          if (!drivePose && !walkPose && targets.some(([id, target]) => delivery.length === 1 ?
              queueFullFor(target, delivery[0], id) :
              deliveryQueue(target, delivery[0], id).length + delivery.length > queueLimit)) {
            onReject({session, reason: 'delivery-queue-full', eventType: kind});
            socket.write('BUSY\n'); continue;
          }
          if (authority?.accepted) {
            try { authority.accepted(event, decision, route, targets.map(([id]) => id)); }
            catch { return reject('authority-commit-failed', fields); }
          }
          if (kind === 0xffffffb0 && (!authority || !actionStates.has(actionKey))) actionStates.set(actionKey, {source: session, terminal: 0});
          if (lifecycle?.allowed && lifecycle.status >= 2) lifecycle.action.terminal = lifecycle.status;
          if (kind === PlayerSpawnAnnouncement) {
            playerOwners.set(simKey, {
              session, pid: session.split('-')[0], slot: Number(fields[5]), announcement: event,
              position: owner?.session === session ? owner.position : null,
              inventory: owner?.session === session ? owner.inventory : null,
              funds: owner?.session === session ? owner.funds : null,
              relationships: owner?.session === session ? owner.relationships : null,
            });
          } else if (kind === PositionSnapshot && owner?.session === session) owner.position = event;
          else if (snapshotName && owner?.session === session) owner[snapshotName] = event;
          for (const [id, target] of targets) {
            if (kind === ManualWalkPoseFinish) {
              const terminal = isManualWalkTerminal(event);
              const obsolete = manualWalkQueuedPoses(target, event.sim, terminal);
              for (const item of obsolete) target.queue.splice(target.queue.indexOf(item), 1);
              if (terminal) target.manualWalkOffered.delete(event.sim);
            }
            for (const frame of delivery) enqueue(target, frame, id);
          }
          peer.last = seq;
          onEvent(event, targets.length);
          socket.write(`ACK ${session} ${seq}\n`);
        } else if (session && fields.length === 1 && fields[0] === 'POLL') {
          const peer = peers.get(session);
          if (!peer.delivery) {
            const queue = peer.control.length ? peer.control : peer.critical.length ? peer.critical : peer.replay.length ? peer.replay : peer.queue;
            if (queue.length) peer.delivery = {item: queue[0], queue};
          }
          const item = peer.delivery?.item;
          if (item?.eventType === ManualWalkPoseStart && !isManualWalkTerminal(item))
            peer.manualWalkOffered.set(item.sim, BigInt(item.target) >> 32n);
          socket.write(item ? `MSG ${item.source} ${item.sequence} ${item.eventType} ${item.sim} ${item.actor} ${item.target}\n` : 'NONE\n');
        } else if (session && fields.length === 3 && fields[0] === 'DELACK') {
          const peer = peers.get(session);
          const queue = peer.delivery?.queue || (peer.control.length ? peer.control : peer.critical.length ? peer.critical : peer.replay.length ? peer.replay : peer.queue);
          const item = peer.delivery?.item || queue[0];
          if (!item || item.source !== fields[1] || String(item.sequence) !== fields[2]) return reject('invalid-delivery-ack', fields);
          if (queue[0] === item) queue.shift();
          if (item.eventType === ManualWalkPoseFinish && peer.manualWalkOffered.get(item.sim) === (BigInt(item.target) >> 32n))
            peer.manualWalkOffered.delete(item.sim);
          peer.delivery = null; socket.write('DELIVERED\n');
        } else return reject('invalid-command', fields);
      }
    });
    socket.on('close', () => {
      if (!session || peers.get(session)?.socket !== socket) return;
      const departing = peers.get(session);
      departing.socket = null;
      onConnection(session, false, identity);
      for (const [sim, owner] of playerOwners) {
        if (owner.session !== session) continue;
        playerOwners.delete(sim); retiredSlots.add(sim);
        const event = {source: '0-0', sequence: controlSequence++ >>> 0, eventType: PlayerDisconnected, sim, actor: 0, target: 0};
        for (const [otherSession, peer] of peers) {
          if (otherSession === session || !peer.socket || peer.socket.destroyed) continue;
          // Keep an already offered frame until DELACK. Other stale actor data
          // must not resurrect the Sim after the high-priority departure.
          for (const queue of [peer.replay, peer.queue, peer.critical]) {
            for (let index = queue.length - 1; index >= 0; --index)
              if (queue[index].sim === sim && queue[index] !== peer.delivery?.item) queue.splice(index, 1);
          }
          peer.manualWalkOffered.delete(sim);
          peer.control.push(event);
        }
        // Keep terminal action tombstones: the remaining replicas may still
        // acknowledge failure/cleanup for this root after receiving departure.
        for (const action of actionStates.values()) if (action.source === session) action.terminal = 3;
      }
      // A departed slot is terminal while anyone remains in this world. Once
      // everybody leaves, the next launcher session may reuse the two slots.
      if (playerOwners.size === 0 && ![...peers.values()].some(peer => peer.socket && !peer.socket.destroyed)) {
        retiredSlots.clear(); actionStates.clear();
      }
    });
  });
  function reset() {
    if ([...peers.values()].some(peer => peer.socket && !peer.socket.destroyed)) throw Error('Cannot reset a relay with connected players.');
    peers.clear(); playerOwners.clear(); actionStates.clear(); retiredSlots.clear(); positionAuthority = null; controlSequence = 0;
  }
  function emitControl(eventType, sim, actor, target, {sessions, priority = true} = {}) {
    const event = {source: '0-0', sequence: controlSequence++ >>> 0, eventType, sim: String(sim), actor: String(actor), target: String(target)};
    for (const [session, peer] of peers) if ((!sessions || sessions.includes(session)) && peer.socket && !peer.socket.destroyed) {
      // The recurring world clock must wait behind action/inventory commits.
      // With public-tunnel latency, keeping it in the control queue can starve
      // those commits forever even though each old clock is coalesced.
      const clock = eventType === 0xffffffc2;
      const queue = priority && !clock ? peer.control : peer.queue;
      if (priority && eventType === 0xffffffc2)
        for (let index = queue.length - 1; index >= 0; --index)
          if (queue[index].eventType === eventType && queue[index].sim === String(sim) && queue[index] !== peer.delivery?.item)
            queue.splice(index, 1);
      if (queue.length >= queueLimit) {peer.socket.destroy(); continue;}
      if (clock) queue.splice(peer.delivery?.queue === queue ? 1 : 0, 0, event);
      else queue.push(event);
    }
    return event;
  }
  function deliver(event, sessions) {
    for (const session of sessions) {
      const peer = peers.get(session); if (!peer?.socket || peer.socket.destroyed) continue;
      const queue = deliveryQueue(peer, event, session);
      if (!queue.includes(event) && queue.length >= queueLimit) throw Error('committed-delivery-queue-full');
      enqueue(peer, event, session);
    }
  }
  function reactivate(sim) {
    sim = String(sim); retiredSlots.delete(sim); playerOwners.delete(sim);
    // Let the survivor finish terminal controls for the old incarnation
    // before it receives the new roster announcement.
    for (const peer of peers.values()) for (const queue of [peer.queue, peer.replay, peer.control, peer.critical])
      for (let index = queue.length - 1; index >= 0; --index)
        if (queue[index].sim === sim && queue[index] !== peer.delivery?.item &&
            !(queue[index].source === '0-0' && (queue[index].eventType === 0xffffffb1 || queue[index].eventType === 0xffffffc4)))
          queue.splice(index, 1);
  }
  return { server, peers, playerOwners, actionStates, reset, emitControl, deliver, reactivate, listen: () => new Promise((resolve, reject) => { server.once('error', reject); server.listen(port, host, () => { server.off('error', reject); resolve(server.address()); }); }) };
}

if (require.main === module) {
  const { createChatRelay } = require('./chat-relay');
  const chat = createChatRelay();
  let observed = 0;
  const relay = createRelay({ authoritativePositions: true,
    onReject: diagnostic => console.log(JSON.stringify({relayRejected: diagnostic})),
    onConnection: (session, connected) => chat.observeConnection(session, connected), onEvent: (event, targets) => {
    chat.observeEvent(event);
    if (event.eventType === 0xfffffff2) {
      if (++observed % 100 === 1) console.log(JSON.stringify({interactionObservations: observed, last: event}));
    } else console.log(JSON.stringify({event, targets}));
  } });
  relay.listen().then(address => console.log(`Relay local ouvindo ${address.address}:${address.port}`)).catch(error => { console.error(error); process.exitCode = 1; });
  chat.listen().then(address => console.log(`Chat local ouvindo ${address.address}:${address.port}`)).catch(error => { console.error(error); process.exitCode = 1; relay.server.close(); });
}
module.exports = { createRelay, PlayerSpawnAnnouncement, PlayerDisconnected, PositionSnapshot, PlayerSimBase, PlayerStateFrames, OwnerSyncFrames, ManualWalkPoseStart, ManualWalkPoseFinish, isManualWalkTerminal };
