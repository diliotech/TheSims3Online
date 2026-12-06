const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {createRelay, PlayerSimBase, PlayerSpawnAnnouncement, ManualWalkPoseStart, ManualWalkPoseFinish, isManualWalkTerminal} = require('./event-relay');
const {createChatRelay} = require('./chat-relay');
const {sha256, httpError, safeRelative, containedPath, wireTokens, createArtifactStore, worldManifest} = require('./network-artifact-store');
const {deriveClaims, readClaimSidecar} = require('./server-wire-claims');
const {ActionCoordinator} = require('./server-action-coordinator');
const {WorldClock} = require('./server-world-clock');
const {canonicalPlayerName} = require('./player-name');
const {LiveBuyPlacement, readPlacement} = require('./live-buy-placements');
const {LiveBuildWalls, readWallBatch, currentWallCommits, saveWalls, restoreWalls} = require('./live-build-walls');
const BuyPresenceFrame = 0xffffffd8;

const PROTOCOL = 'TS3-MULTIPLAYER/2';
const DriveCarContactStart = 0xffffffd1, DriveCarContactFinish = 0xffffffd2;
const DriveParkStart = 0xffffffd3, DriveParkFinish = 0xffffffd4;
const DriveParkPushStart = 0xffffffd5, DriveParkPushFinish = 0xffffffd6;
const F = {DRAIN: 0xffffffc0, CLOCK: 0xffffffc1, CLOCK_REF: 0xffffffc2, REJOIN: 0xffffffc3, FINAL: 0xffffffc4,
  STATE: 0xffffffc5, REPAIR: 0xffffffc6, CHECKPOINT: 0xffffffc7, READY: 0xffffffc8, COMMAND: 0xffffffb0, LIFECYCLE: 0xffffffb1};
const uint = value => {
  value = String(value);
  if (!/^\d{1,20}$/.test(value) || BigInt(value) > 0xffffffffffffffffn) throw httpError(422, 'invalid-unsigned-value');
  return value;
};
const wire = values => values.map(value => {value = String(value); return `${value.length}:${value}`;}).join('');
function fishingProgress(value) {
  if (value === undefined) return null;
  const match = /^(10|[0-9]):(0|[1-9][0-9]{0,9})$/.exec(value);
  if (!match || Number(match[2]) > 0x7f7fffff) throw httpError(422, 'invalid-fishing-progress');
  return {level: Number(match[1]), value};
}
function compatible(value) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) throw httpError(400, 'compatibility-required');
  const result = {};
  for (const key of Object.keys(value).sort()) {
    if (!/^[a-z][a-z0-9_-]{0,31}$/i.test(key) || typeof value[key] !== 'string' || !value[key] || value[key].length > 128) throw httpError(400, 'invalid-compatibility');
    result[key] = value[key];
  }
  for (const key of ['game', 'mod', 'bridge', 'overlay', 'content']) if (!result[key]) throw httpError(400, `compatibility-${key}-required`);
  return result;
}
function sameCompatibility(left, right) {return JSON.stringify(compatible(left)) === JSON.stringify(compatible(right));}
function decodeFloat(value) {const b = Buffer.allocUnsafe(4); b.writeUInt32LE(Number(BigInt(value) & 0xffffffffn)); return b.readFloatLE();}
function encodeFloat(value) {const b = Buffer.allocUnsafe(4); b.writeFloatLE(value); return BigInt(b.readUInt32LE());}
function finite(value) {const number = Number(value); if (!Number.isFinite(number) || Math.abs(number) >= 65536) throw httpError(422, 'invalid-state-coordinate'); return number;}
function distance(a, b) {return (a.x - b.x) ** 2 + (a.y - b.y) ** 2 + (a.z - b.z) ** 2;}
const renameWait = new Int32Array(new SharedArrayBuffer(4));
const retryableReplace = error => process.platform === 'win32' && ['EPERM', 'EACCES', 'EBUSY'].includes(error.code);
function atomicJson(file, value) {
  const temporary = `${file}.tmp-${crypto.randomUUID()}`;
  try {
    fs.writeFileSync(temporary, JSON.stringify(value), {flag: 'wx'});
    // Windows readers may briefly open the old file without FILE_SHARE_DELETE.
    // Retry the same atomic replace, keeping subsequent commits ordered.
    for (let delay = 8; ; delay *= 2) {
      try {fs.renameSync(temporary, file); break;}
      catch (error) {
        if (!retryableReplace(error) || delay > 128) throw error;
        Atomics.wait(renameWait, 0, 0, delay);
      }
    }
  }
  finally {if (fs.existsSync(temporary)) fs.unlinkSync(temporary);}
}

function createNetworkServer({host = '127.0.0.1', httpPort = 47649, eventPort = 47647, chatPort = 47648,
  worldDirectory, storageDirectory = path.resolve(__dirname, '../artifacts/network-server'), compatibility = null,
  strictPackages = false, onLog = () => {}} = {}) {
  if (!worldDirectory) throw Error('worldDirectory is required.');
  const world = worldManifest(worldDirectory), expected = compatibility ? compatible(compatibility) : null;
  storageDirectory = path.resolve(storageDirectory); fs.mkdirSync(storageDirectory, {recursive: true});
  const stateFile = path.join(storageDirectory, 'active-room.json');
  const credentials = new Map(), sessions = new Map();
  // Ride permissions belong to live actions only; they are never checkpointed.
  const pendingRides = new Map(), activeRides = new Map();
  const drivePoses = new Map(), driveContacts = new Map(), driveContactCounters = new Map();
  const stoppedDrivePoses = new Map(), parkedCars = new Map(), pendingParkPushes = new Map(), parkPushCounters = new Map();
  const latestDriveActions = new Map(), driveTerminalSources = new Map();
  let room = null, incompatiblePersistedRoom = false, nextPlayerId = 100000 + crypto.randomInt(100000000), addresses = null, coordinator, relay, closed = false, lastClockPersist = 0;
  let deferredPresenceWrite = false;
  function makeRoom(roomId, clientCompatibility, restored) {
    const sessionId = restored?.sessionId || crypto.randomUUID();
    if (!/^[a-zA-Z0-9_-]{1,80}$/.test(sessionId)) throw Error('Invalid persisted room identity.');
    const folder = path.join(storageDirectory, sessionId); fs.mkdirSync(folder, {recursive: true});
    const result = {roomId, sessionId, players: [], compatibility: expected || clientCompatibility,
      saveName: `TS3MP-${sessionId}.sims3`, store: createArtifactStore(path.join(folder, 'artifacts'), {strictPackages}),
      order: restored?.order || 0, repairSequence: restored?.repairSequence || 0, latestAction: new Map(), lastParticipantAction: new Map(), admitted: new Map(),
      relationships: new Map(restored?.relationships || []), funds: new Map(restored?.funds || []), clock: new WorldClock({snapshot: restored?.clock}),
      lamps: new Map(restored?.lamps || []), placements: new Map(restored?.placements || []), journal: path.join(folder, 'commits.jsonl')};
    result.walls = restoreWalls(restored?.walls, result.store);
    if (restored) for (const data of restored.players) {
      if (![1, 2].includes(data.slot) || !Number.isSafeInteger(data.incarnation) || data.incarnation < 1 || !/^[a-f0-9]{64}$/.test(data.resumeHash)) throw Error('Invalid persisted player.');
      result.players.push({...data, room: result, roomId, connected: false, retired: true, ready: false, token: null, session: null, joinedAt: 0, stateParts: null});
      nextPlayerId = Math.max(nextPlayerId, Number(data.playerId));
      if (data.checkpoint) for (const key of [data.checkpoint.familyKey, data.checkpoint.inventory.manifestKey, data.checkpoint.inventory.packageKey]) result.store.read(key);
    }
    return result;
  }
  function persist() {
    if (!room) return;
    atomicJson(stateFile, {version: 2, roomId: room.roomId, sessionId: room.sessionId, compatibility: room.compatibility,
      worldManifestHash: world.sha256, order: room.order, repairSequence: room.repairSequence, clock: room.clock.snapshot(),
      lamps: [...room.lamps], placements: [...room.placements], walls: saveWalls(room.walls.segments, room.walls.order),
      relationships: [...room.relationships], funds: [...room.funds], players: room.players.map(player => ({
        slot: player.slot, playerId: player.playerId, sim: player.sim, name: player.name, incarnation: player.incarnation,
        resumeHash: player.resumeHash, everSpawned: Boolean(player.everSpawned), checkpoint: player.checkpoint || null, inventory: player.inventory || null,
        canonicalState: player.canonicalState || null, restoreCheckpoint: player.restoreCheckpoint || null,
      }))});
    deferredPresenceWrite = false;
  }
  function persistPresence() {
    try {persist();}
    catch (error) {
      // A connection notification is not an acknowledged checkpoint. A reader
      // holding the file longer than the retry budget must not kill the room.
      if (!deferredPresenceWrite) onLog({type: 'room-storage-error', code: error.code, message: error.message});
      deferredPresenceWrite = true;
    }
  }
  if (fs.existsSync(stateFile)) {
    const saved = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
    let matches = false;
    try {matches = saved.version === 2 && saved.worldManifestHash === world.sha256 && (!expected || sameCompatibility(saved.compatibility, expected));}
    catch { /* An invalid compatibility record must never become a fresh room. */ }
    if (matches) room = makeRoom(saved.roomId, saved.compatibility, saved);
    else incompatiblePersistedRoom = true;
  }
  function journal(value) {if (room) fs.appendFileSync(room.journal, JSON.stringify({...value, order: ++room.order}) + '\n');}
  function liveSessions() {return [...relay.peers].filter(([, peer]) => peer.socket && !peer.socket.destroyed).map(([session]) => session);}
  function playerForSim(sim) {return room?.players.find(player => player.sim === String(sim));}
  function liveDrive(sim, source) {
    const action = coordinator.actions.get(`${sim}:${source}`);
    return action?.event.manualDrive && !action.stopped && !action.finalized ? action : null;
  }
  function liveRide(sim, source) {
    const action = coordinator.actions.get(`${sim}:${source}`);
    return action?.event.rideAlong && !action.stopped && !action.finalized ? action : null;
  }
  function clearRideAction(sim, source) {
    const pending = pendingRides.get(sim), active = activeRides.get(sim);
    if (pending?.source === source) pendingRides.delete(sim);
    if (active?.source === source) activeRides.delete(sim);
    for (const [passenger, ride] of pendingRides) if (ride.driver === sim && ride.driveSource === source) pendingRides.delete(passenger);
    for (const [passenger, ride] of activeRides) if (ride.driver === sim && ride.driveSource === source) activeRides.delete(passenger);
  }
  function clearRidesForSim(sim) {
    pendingRides.delete(sim); activeRides.delete(sim);
    for (const [passenger, ride] of pendingRides) if (ride.driver === sim) pendingRides.delete(passenger);
    for (const [passenger, ride] of activeRides) if (ride.driver === sim) activeRides.delete(passenger);
  }
  function freshRevision(event, player) {return (BigInt(event.actor) >> 32n) === BigInt(player.incarnation);}
  function control(type, sim, actor, target, options) {return relay.emitControl(type, sim, actor, target, options);}
  function rejectAction(event, reason) {
    const key = `${event.sim}:${event.actor}`;
    const state = relay.actionStates.get(key) || {source: event.source}; state.terminal = 3; relay.actionStates.set(key, state);
    control(F.LIFECYCLE, event.sim, event.actor, 3);
    const author = sessions.get(event.source);
    const messages = {
      'participant-disconnected': 'The interaction ended because a participant left the room.',
      'source-disconnected': 'The player who started the action left the room.',
      'action-resources-busy': 'The Sim or object is busy and the action queue is full.',
      'source-no-longer-ready': 'Your Sim is not ready to start this action yet.',
      'recovery-barrier': 'The action was interrupted to synchronize a joining player.',
      'recovery-not-ready': 'Wait for the other player to finish joining before starting an action.',
    };
    const message = 'System: ' + (messages[reason] || 'The server could not confirm this action.');
    if (author && !author.retired) chat.notifyPlayer(author.playerId, message);
    if (reason === 'participant-disconnected' && (!author || author.retired))
      for (const peer of room.players) if (peer.connected && !peer.retired) chat.notifyPlayer(peer.playerId, message);
    journal({type: 'action-rejected', sim: event.sim, command: event.actor, reason});
  }
  function finalizeAction(event) {
    control(F.FINAL, event.sim, event.actor, ++room.order);
    const state = relay.actionStates.get(`${event.sim}:${event.actor}`); if (state) state.finalized = true;
  }
  function stopLiveActionsForJoin() {
    for (const waiting of [...coordinator.pending.values()]) coordinator.finishPending(waiting.event, 'recovery-barrier');
    for (const action of coordinator.actions.values()) if (!action.finalized) {
      action.stopped = true; action.stoppedAt ||= Date.now(); rejectAction(action.event, 'recovery-barrier');
    }
    pendingRides.clear(); activeRides.clear();
  }
  // Keep the old membership until active roots drain and their owners publish
  // a fresh checkpoint. New proposals cannot starve a waiting player.
  async function waitForJoinCheckpoint(res) {
    const owners = new Map();
    for (const action of new Set(coordinator.resources.values())) {
      const owner = playerForSim(action.event.sim);
      if (owner && !owner.retired) owners.set(owner, owner.checkpoint?.revision);
    }
    coordinator.joinWaiting = true;
    try {
      const deadline = performance.now() + 4000;
      while (performance.now() < deadline && (coordinator.resources.size ||
        [...owners].some(([owner, revision]) => !owner.retired && owner.checkpoint?.revision === revision))) {
        if (closed || res.destroyed) throw httpError(409, 'join-aborted');
        await new Promise(resolve => setTimeout(resolve, 75));
      }
      if (closed || res.destroyed) throw httpError(409, 'join-aborted');
    } finally {
      coordinator.joinWaiting = false;
      if (res.destroyed && !closed) coordinator.flush();
    }
  }
  function commitAction(event, action) {
    const key = `${event.sim}:${event.actor}`, player = playerForSim(event.sim);
    if (!player || player.session !== event.source || player.retired || !player.ready) {rejectAction(event, 'source-no-longer-ready'); return;}
    if (!room.admitted.has(key)) {
      if (event.manualDrive) {
        parkedCars.delete(event.sim); stoppedDrivePoses.delete(event.sim);
        pendingParkPushes.delete(event.sim);
        latestDriveActions.set(event.sim, event.actor); driveTerminalSources.delete(event.sim);
      }
      const order = ++room.order;
      room.admitted.set(key, {order, sim: event.sim, command: event.actor, checksum: event.target}); room.latestAction.set(event.sim, order);
      for (const claim of coordinator.actions.get(key)?.claims || []) {
        if (claim.startsWith('sim:')) room.lastParticipantAction.set(claim.slice(4), order);
      }
      fs.appendFileSync(room.journal, JSON.stringify({type: 'action-admitted', order, sim: event.sim, command: event.actor,
        checksum: event.target, queueMs: action?.queueMs ?? 0}) + '\n');
    }
    relay.actionStates.set(key, {source: event.source, terminal: 0});
    if (action) relay.deliver(event, [...action.expected]);
  }
  function configureCoordinator() {
    coordinator = new ActionCoordinator({reject: rejectAction, finalize: finalizeAction, grant: commitAction,
      compareDrain(event, samples) {
        const row = {type: 'action-posture-divergence', sim: event.sim, command: event.actor, samples};
        try {journal(row);}
        catch (error) {onLog({type: 'action-posture-diagnostic-error', code: error.code});}
        onLog(row);
      }});
  }
  function authenticate(session, token) {
    const player = sessions.get(session);
    if (player && !player.connected && Date.now() - player.joinedAt > 15 * 60 * 1000) player.retired = true;
    if (!player || player.retired || typeof token !== 'string' || token.length !== player.token.length) return null;
    return crypto.timingSafeEqual(Buffer.from(token), Buffer.from(player.token)) ? player : null;
  }
  function authenticateHttp(req, roomId) {
    const match = /^Bearer ([a-f0-9]{64})$/.exec(req.headers.authorization || ''), player = match ? credentials.get(match[1]) : null;
    if (!room || room.roomId !== roomId || !player || player.room !== room || player.retired) throw httpError(401, 'authentication-required');
    return player;
  }
  function artifact(key, checksum) {
    const entry = room.store.get(key);
    if (!entry) throw httpError(422, 'required-artifact-missing');
    if (checksum !== undefined && entry.checksum !== checksum) throw httpError(422, 'artifact-checksum-mismatch');
    return room.store.read(key);
  }
  function currentState(player, event) {
    const sequence = Number(BigInt(event.target) >> 32n), part = event.eventType - 0xffffffa0;
    if (!sequence) throw httpError(422, 'invalid-state-sequence');
    let state = player.stateParts;
    if (!state || sequence > state.sequence) state = player.stateParts = {sequence, packets: []};
    if (sequence !== state.sequence) return;
    state.packets[part] = {actor: event.actor, target: event.target};
    if (![0, 1, 2].every(index => state.packets[index])) return;
    const [position, forward, outfit] = state.packets;
    const p = {x: finite(decodeFloat(position.actor)), y: finite(decodeFloat(BigInt(position.actor) >> 32n)), z: finite(decodeFloat(position.target))};
    const f = {x: finite(decodeFloat(forward.actor)), y: finite(decodeFloat(forward.target)), z: finite(decodeFloat(BigInt(forward.actor) >> 32n))};
    const low = Number(BigInt(outfit.target) & 0xffffffffn), categoryCode = low >>> 16;
    if (categoryCode > 19 || f.x ** 2 + f.y ** 2 + f.z ** 2 < 0.25 || f.x ** 2 + f.y ** 2 + f.z ** 2 > 2.25) throw httpError(422, 'invalid-complete-state');
    const previous = player.canonicalState;
    player.canonicalState = {sequence, position: p, forward: f, outfit: {category: 1 << categoryCode, index: low & 0xffff},
      positionPacket: position, forwardPacket: forward, outfitPacket: outfit};
    // A complete idle pose can outlive the server process before its next
    // clock write. An unchanged heartbeat carries a new sequence only.
    if (player.checkpoint && outfit.actor !== '0' && (!previous ||
        previous.position.x !== p.x || previous.position.y !== p.y || previous.position.z !== p.z ||
        previous.forward.x !== f.x || previous.forward.y !== f.y || previous.forward.z !== f.z ||
        previous.outfitPacket.actor !== outfit.actor)) persist();
  }
  function relationshipReport(event, identity) {
    const {bytes} = artifact(`actions/relationship-${identity.slot}-${event.actor}.wire`, event.target), tokens = wireTokens(bytes.toString('utf8'));
    if (tokens[0] !== 'TS3RS1' || tokens[3] !== event.actor) throw httpError(422, 'relationship-identity-mismatch');
    const a = BigInt(uint(tokens[1])), b = BigInt(uint(tokens[2]));
    if (a <= PlayerSimBase || b <= PlayerSimBase || a > PlayerSimBase + 2n || b > PlayerSimBase + 2n || a === b || ![a.toString(), b.toString()].includes(event.sim)) throw httpError(422, 'relationship-pair-invalid');
    const candidates = room.players.filter(player => !player.retired && [a.toString(), b.toString()].includes(player.sim));
    const pair = [a, b].sort((left, right) => left < right ? -1 : 1).join(':');
    candidates.sort((left, right) => (room.latestAction.get(right.sim) || 0) - (room.latestAction.get(left.sim) || 0) || sha256(`${room.sessionId}:${pair}:${left.playerId}`).localeCompare(sha256(`${room.sessionId}:${pair}:${right.playerId}`)));
    return {route: candidates[0] === identity, echo: true, relationshipPair: pair};
  }
  function checkpointReport(event, player) {
    const {bytes} = artifact(`checkpoints/${event.sim}-${event.actor}.wire`, event.target), values = wireTokens(bytes.toString('utf8'));
    if (![18, 19, 20].includes(values.length) || values[0] !== 'TS3CHECK1' || values[1] !== event.sim || values[2] !== String(player.incarnation) || values[3] !== event.actor)
      throw httpError(422, 'checkpoint-identity-mismatch');
    const [, , , revision, familyKey, inventoryGeneration, inventoryManifestKey, inventoryPackageKey, funds, px, py, pz, fx, fy, fz, category, index, logicalInventoryDigest] = values;
    if (coordinator.busy(player.sim)) return {route: false, checkpointBusy: true};
    if (familyKey !== `checkpoints/${player.sim}-${revision}.package`) throw httpError(422, 'checkpoint-family-key');
    artifact(familyKey); artifact(inventoryManifestKey); artifact(inventoryPackageKey);
    if (!player.inventory || player.inventory.actor !== inventoryGeneration || inventoryManifestKey !== `inventory/${player.sim}-${inventoryGeneration}.wire` || inventoryPackageKey !== `inventory/${player.sim}-${inventoryGeneration}.package`)
      return {route: false, checkpointStale: true};
    const money = Number(uint(funds)), outfitCategory = Number(uint(category)), outfitIndex = Number(uint(index));
    if (money > 99999999 || !Number.isSafeInteger(outfitCategory) || outfitCategory < 1 || outfitCategory > 0x80000 || (outfitCategory & (outfitCategory - 1)) || outfitIndex > 65535 || !/^\d{1,20}$/.test(logicalInventoryDigest)) throw httpError(422, 'invalid-checkpoint-state');
    const position = {x: finite(px), y: finite(py), z: finite(pz)}, forward = {x: finite(fx), y: finite(fy), z: finite(fz)};
    const lot = values.length >= 19 ? uint(values[18]) : player.canonicalState?.outfitPacket.actor;
    const fishing = fishingProgress(values[19]);
    if (!lot || lot === '0') return {route: false, checkpointStale: true};
    const length = forward.x ** 2 + forward.y ** 2 + forward.z ** 2; if (length < 0.25 || length > 2.25) throw httpError(422, 'invalid-checkpoint-forward');
    const old = player.checkpoint;
    if (old && BigInt(old.revision) > BigInt(revision)) return {route: false, checkpointStale: true};
    if (old?.revision === revision) {
      if (old.checksum !== event.target) throw httpError(422, 'checkpoint-revision-conflict');
      return {route: true, echo: true, checkpoint: old};
    }
    return {route: true, echo: true, checkpoint: {revision, incarnation: player.incarnation, checksum: event.target, familyKey,
      inventory: {generation: inventoryGeneration, manifestKey: inventoryManifestKey, packageKey: inventoryPackageKey},
      ...(fishing && {fishing, fishingAction: room.lastParticipantAction.get(player.sim) ?? null}),
      funds: money, position, forward, lot, outfit: {category: outfitCategory, index: outfitIndex}, logicalInventoryDigest}};
  }
  function packetsFromCheckpoint(checkpoint) {
    const sequence = 1n;
    const positionPacket = {actor: String(encodeFloat(checkpoint.position.x) | encodeFloat(checkpoint.position.y) << 32n), target: String(encodeFloat(checkpoint.position.z) | sequence << 32n)};
    const forwardPacket = {actor: String(encodeFloat(checkpoint.forward.x) | encodeFloat(checkpoint.forward.z) << 32n), target: String(encodeFloat(checkpoint.forward.y) | sequence << 32n)};
    let categoryCode = 0, value = checkpoint.outfit.category; while ((value >>>= 1)) ++categoryCode;
    const outfitPacket = {actor: checkpoint.lot || '0', target: String((sequence << 32n) | BigInt(categoryCode << 16 | checkpoint.outfit.index))};
    return {positionPacket, forwardPacket, outfitPacket};
  }
  function recoveryCheckpoint(player) {
    if (!player.checkpoint) return null;
    // A second disconnect can occur while the restored Sim is loading, before
    // that incarnation has committed anything. Retain its agreed arrival.
    const checkpoint = structuredClone(player.restoreCheckpoint?.revision === player.checkpoint.revision ?
      player.restoreCheckpoint : player.checkpoint);
    // Newer scalar/transform state may be combined only while inventory still
    // refers to the exact confirmed checkpoint generation.
    if (player.inventory?.actor === checkpoint.inventory.generation) {
      const state = player.canonicalState;
      if (state && state.outfitPacket.actor !== '0') {
        checkpoint.position = state.position; checkpoint.forward = state.forward;
        checkpoint.outfit = state.outfit; checkpoint.lot = state.outfitPacket.actor;
      }
      const funds = room.funds.get(player.sim); if (funds) checkpoint.funds = Number(funds.target);
    }
    return {...checkpoint, ...packetsFromCheckpoint(checkpoint)};
  }
  function recoveryView(player) {
    return {sessionId: room.sessionId, incarnation: player.incarnation, restoring: player.restoring, checkpoint: player.restoring ? player.restoreCheckpoint : recoveryCheckpoint(player),
      players: room.players.map(peer => ({slot: peer.slot, incarnation: peer.incarnation, connected: !peer.retired, checkpoint: recoveryCheckpoint(peer)})),
      relationships: [...room.relationships.values()].map(value => value.event), clock: room.clock.snapshot()};
  }
  function divergenceReport(event, player) {
    const tokens = wireTokens(artifact(`state/${event.sim}-${event.actor}.wire`, event.target).bytes.toString('utf8'));
    if (![14, 15].includes(tokens.length) || tokens[0] !== 'TS3STATE1' || tokens[1] !== player.sim || tokens[2] !== event.actor) throw httpError(422, 'invalid-divergence-report');
    const [, , , observed, generation, sequence, funds, px, py, pz, category, index, digest, idle] = tokens;
    const target = playerForSim(observed), canonical = target?.canonicalState;
    if (!target || target.retired || idle !== '1' || coordinator.busy(observed) || !canonical || !target.inventory || target.inventory.actor !== generation || String(canonical.sequence) !== sequence) return null;
    const checkpoint = target.checkpoint, canonicalDigest = checkpoint?.inventory.generation === generation ? checkpoint.logicalInventoryDigest : '';
    const position = {x: finite(px), y: finite(py), z: finite(pz)}, money = room.funds.get(observed)?.target;
    const domains = [];
    if (distance(position, canonical.position) > 0.0625) domains.push('position');
    if (Number(category) !== canonical.outfit.category || Number(index) !== canonical.outfit.index) domains.push('outfit');
    if (money !== undefined && funds !== money) domains.push('funds');
    if (canonicalDigest && digest !== canonicalDigest) domains.push('inventory');
    const fishing = fishingProgress(tokens[14]);
    let fields;
    if (domains.length) {
      const manifestKey = `inventory/${observed}-${generation}.wire`, packageKey = `inventory/${observed}-${generation}.package`;
      artifact(manifestKey); artifact(packageKey);
      fields = ['TS3REPAIR1', generation, manifestKey, packageKey, money ?? funds,
        canonical.positionPacket.actor, canonical.positionPacket.target, canonical.forwardPacket.actor, canonical.forwardPacket.target,
        canonical.outfitPacket.actor, canonical.outfitPacket.target, canonicalDigest || digest];
    } else if (observed !== player.sim && fishing && canonicalDigest && checkpoint.incarnation === target.incarnation &&
        checkpoint.fishingAction === (room.lastParticipantAction.get(observed) ?? null) &&
        checkpoint.fishing?.level === fishing.level && checkpoint.fishing.value !== fishing.value) {
      domains.push('fishing-xp');
      fields = ['TS3FISHXP1', generation, sequence, fishing.value, checkpoint.fishing.value];
    } else return null;
    const repairSequence = String(++room.repairSequence);
    const payload = wire([fields[0], observed, repairSequence, ...fields.slice(1)]);
    const saved = room.store.putServer(`control/repair-${observed}-${repairSequence}.wire`, Buffer.from(payload));
    return {sim: observed, sequence: repairSequence, checksum: saved.checksum, domains, generation,
      stateSequence: sequence, lastAdmissionOrder: room.lastParticipantAction.get(observed) ?? null};
  }
  const authority = {
    version: 10, authenticate,
    replay(session) {
      if (!room) return [];
      const controls = room.players.filter(player => !player.retired).map(player => control(F.REJOIN, player.sim, player.incarnation, player.checkpoint?.revision || '0', {sessions: []}));
      return [...controls, ...room.lamps.values(), ...[...room.placements.values()].map(item => item.event),
        ...currentWallCommits(room.walls.segments).map(item => item.event),
        ...room.players.filter(player => !player.retired && player.buyPresence && player.buyPresence.target !== '0')
          .map(player => player.buyPresence),
        ...[...room.relationships.values()].sort((a, b) => a.order - b.order).map(item => item.event)];
    },
    validateEvent({event, identity, actionStates}) {
      if (!room || !identity || identity.room !== room || identity.retired || identity.session !== event.source || sessions.get(event.source) !== identity) return {error: 'room-not-active'};
      const kind = event.eventType, own = event.sim === identity.sim;
      if ([F.CLOCK, F.STATE, F.CHECKPOINT, F.READY].includes(kind) && !own) return {error: 'assigned-sim-mismatch'};
      if ([F.COMMAND, 0xffffffa3, 0xffffffa6, 0xffffffa7, 0xffffffae, 0xffffffaf,
           DriveCarContactStart, DriveParkStart, DriveParkPushStart, ManualWalkPoseStart, 0xffffffac,
           0xffffffb2, 0xffffffb3, 0xffffffbc, 0xffffffbd, 0xffffffbe, 0xffffffbf,
           F.STATE, F.CHECKPOINT].includes(kind) && !freshRevision(event, identity)) return {error: 'stale-player-incarnation'};
      try {
        if (kind === BuyPresenceFrame) {
          if (!own || !identity.ready || !freshRevision(event, identity) || !['0', '1', '2'].includes(event.target))
            return {error: 'invalid-buy-presence'};
          if (identity.buyPresence && BigInt(event.actor) <= BigInt(identity.buyPresence.actor))
            return {route: false};
          return {route: true, buyPresence: true};
        }
        if (kind === LiveBuyPlacement) {
          if (!own || !identity.ready || !freshRevision(event, identity)) return {error: 'invalid-buy-placement-owner'};
          if (identity.buyRevision && BigInt(event.actor) <= identity.buyRevision) return {route: false};
          const payload = artifact(`actions/buy-${event.sim}-${event.actor}.wire`, event.target).bytes.toString('utf8');
          const placement = readPlacement(payload, event, room.placements);
          return placement ? {route: true, echo: true, placement} : {route: false};
        }
        if (kind === LiveBuildWalls) {
          if (!own || !identity.ready || !freshRevision(event, identity)) return {error: 'invalid-wall-editor'};
          if (identity.wallRevision && BigInt(event.actor) <= identity.wallRevision) return {route: false};
          const payload = artifact(`actions/walls-${event.sim}-${event.actor}.wire`, event.target).bytes.toString('utf8');
          return {route: true, echo: true, walls: readWallBatch(payload, event, room.walls.segments)};
        }
        if (kind >= 0xffffffc9 && kind <= 0xffffffcb) {
          const old = room.lamps.get(event.actor);
          if (!own || !identity.ready || event.actor === '0' || event.target === '0' ||
              (old && old.target !== event.target)) return {error: 'invalid-lamp'};
          if (!old && room.lamps.size >= 512) return {route: false};
          return {route: true, echo: true, lamp: old?.eventType !== kind};
        }
        if (kind === F.CLOCK) return {route: false, clock: room.clock.probe(identity.playerId, event.target)};
        if (kind === F.READY) {
          if (event.actor !== String(identity.incarnation) || (identity.restoring && event.target !== identity.restoreCheckpoint?.revision)) return {error: 'recovery-ready-mismatch'};
          return {route: true, echo: true, ready: true};
        }
        if (kind === F.DRAIN) {
          const sample = Number(BigInt(event.target) & 0xffffffffn);
          if (Number(BigInt(event.target) >> 32n) !== identity.slot || (sample !== 1 && (sample & 3) !== 3))
            return {error: 'invalid-drain-reporter'};
          return {route: false, drained: true, posture: sample === 1 ? undefined : sample >>> 2};
        }
        if (kind === F.STATE) return {route: false, repair: divergenceReport(event, identity)};
        if (kind === F.CHECKPOINT) return checkpointReport(event, identity);
        if (kind === PlayerSpawnAnnouncement) {artifact(`player-${identity.slot}-${identity.incarnation}.package`); return {};}
        if (kind === F.COMMAND) {
          const previous = actionStates.get(`${event.sim}:${event.actor}`);
          if (previous?.finalized || previous?.terminal >= 2) return {route: false};
          if (coordinator.joinWaiting && (coordinator.actions.has(`${event.sim}:${event.actor}`) || coordinator.pending.has(`${event.sim}:${event.actor}`))) return {route: false};
          if (coordinator.joinWaiting || !identity.ready || room.players.some(peer => !peer.retired && !peer.ready)) return {route: false, rejectAction: 'recovery-not-ready'};
          const payload = artifact(`actions/${event.sim}-${event.actor}.wire`, event.target).bytes.toString('utf8');
          const driveTokens = wireTokens(payload);
          event.manualDrive = driveTokens[0] === 'TS3IW4' &&
            ['TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+ManualDrive',
             'TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+ManualDriveCar'].includes(driveTokens[3]);
          event.manualWalk = driveTokens[0] === 'TS3IW4' &&
            driveTokens[3] === 'TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+ManualWalk';
          const rideAlong = driveTokens[0] === 'TS3IW4' &&
            ['TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+RideAlong',
             'TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+RideAlongCar'].includes(driveTokens[3]);
          event.rideAlong = rideAlong;
          let claims = readClaimSidecar(artifact(`actions/${event.sim}-${event.actor}.claims`).bytes.toString('utf8'), event.sim, event.actor, event.target, deriveClaims(payload, event.sim));
          if (room.players.some(player => player.retired && claims.includes(`sim:${player.sim}`)))
            return {route: false, rejectAction: 'participant-disconnected'};
          if (room.players.some(player => player !== identity && !player.retired &&
              player.buyPresence && player.buyPresence.target !== '0' && claims.includes(`sim:${player.sim}`)))
            return {route: false, rejectAction: 'target-in-buy-mode'};
          if (rideAlong) {
            const carTarget = driveTokens[3].endsWith('+RideAlongCar');
            const carBase = 0x5453335000000100n;
            const targets = carTarget ? claims.filter(claim => claim.startsWith('object:') &&
              BigInt(claim.slice(7)) > carBase && BigInt(claim.slice(7)) <= carBase + 8n) :
              claims.filter(claim => claim.startsWith('sim:') && claim !== `sim:${event.sim}`);
            if (targets.length !== 1) return {route: false, rejectAction: 'ride-target-invalid'};
            const driver = carTarget ? String(BigInt(targets[0].slice(7)) - 0x100n) : targets[0].slice(4);
            const driving = [...coordinator.actions.values()].find(action =>
              action.event.sim === driver && action.event.manualDrive && !action.stopped && !action.finalized);
            if (!driving) return {route: false, rejectAction: 'driver-not-driving'};
            event.rideDriver = driver;
            event.rideDriveSource = driving.event.actor;
            // The ride only reads the driver's active vehicle. Keep the
            // passenger claim while the driver's long action owns the driver/car.
            claims = claims.filter(claim => claim !== targets[0]);
          }
          const result = coordinator.propose(event, claims, liveSessions());
          return result.granted ? {route: true, echo: true, command: true, action: result.action || result.existing} : {route: false, deferred: result.deferred, rejectAction: result.reason};
        }
        if (kind === 0xffffffa3) {artifact(`inventory/${event.sim}-${event.actor}.wire`, event.target); artifact(`inventory/${event.sim}-${event.actor}.package`); return {inventory: true};}
        if (kind === 0xffffffa6) {artifact(`actions/${event.sim}-${event.actor}.travel`, event.target); return {};}
        if (kind === ManualWalkPoseStart || kind === ManualWalkPoseFinish) {
          const first = kind === ManualWalkPoseStart ? event : identity.manualWalkPending;
          if (!own || !identity.ready || !first) return {route: false};
          const action = coordinator.actions.get(`${event.sim}:${first.actor}`);
          const header = BigInt(event.target) >> 32n;
          const terminal = isManualWalkTerminal(event);
          const sequence = Number(header & 0x7fffffffn);
          const previous = identity.manualWalkLast;
          const advance = previous?.actor === first.actor ? (sequence - previous.sequence) & 0x7fffffff : 1;
          if (!action?.event.manualWalk || action.finalized || (!terminal && action.stopped) ||
              !sequence || !advance || advance >= 0x40000000 || (previous?.actor === first.actor && previous.terminal))
            return {route: false};
          if (kind === ManualWalkPoseStart) return {route: false, manualWalkPending: event};
          if (BigInt(first.target) >> 32n !== header) return {route: false};
          const x = decodeFloat(BigInt(first.target) & 0xffffffffn);
          const y = decodeFloat(BigInt(event.actor) & 0xffffffffn);
          const z = decodeFloat(BigInt(event.actor) >> 32n);
          const gait = Number(BigInt(event.target) >> 16n & 0xffffn);
          if (![x, y, z].every(value => Number.isFinite(value) && Math.abs(value) < 65536) || gait > 4)
            return {error: 'invalid-manual-walk-pose'};
          return {route: true, delivery: [first, event], manualWalkLast: {
            actor: first.actor, sequence, terminal, gait, position: {x, y, z}
          }};
        }
        if (kind === 0xffffffa7) {
          const action = coordinator.actions.get(`${event.sim}:${event.actor}`);
          const terminal = event.target === '0';
          if (!own || !action?.event.manualDrive || latestDriveActions.get(event.sim) !== event.actor ||
              driveTerminalSources.get(event.sim) === event.actor ||
              (!terminal && (action.stopped || action.finalized ||
                actionStates.get(`${event.sim}:${event.actor}`)?.terminal >= 2)))
            return {route: false};
          identity.drivePosePending = terminal ? null : {source: event.actor, first: event.target};
          return {route: true, driveStop: terminal ? {sim: event.sim, source: event.actor} : null};
        }
        if (kind === 0xffffffa8) {
          const pending = identity.drivePosePending;
          identity.drivePosePending = null;
          if (!own || !pending || !liveDrive(event.sim, pending.source)) return {route: false};
          const x = decodeFloat(BigInt(pending.first) & 0xffffffffn);
          const y = decodeFloat(BigInt(event.actor) & 0xffffffffn);
          const z = decodeFloat(BigInt(event.actor) >> 32n);
          const fx = decodeFloat(BigInt(event.target) & 0xffffffffn);
          const fz = decodeFloat(BigInt(event.target) >> 32n);
          if (![x, y, z, fx, fz].every(value => Number.isFinite(value) && Math.abs(value) < 65536) ||
              fx * fx + fz * fz < 0.25 || fx * fx + fz * fz > 2.25) return {error: 'invalid-drive-pose'};
          const headingLength = Math.hypot(fx, fz);
          return {route: true, drivePose: {sim: event.sim, source: pending.source,
            position: {x, y, z}, forward: {x: fx / headingLength, z: fz / headingLength}, at: Date.now()}};
        }
        if (kind === 0xffffffae) {
          const action = coordinator.actions.get(`${event.sim}:${event.actor}`);
          if (!own || !action?.event.manualDrive || action.stopped || action.finalized ||
              actionStates.get(`${event.sim}:${event.actor}`)?.terminal >= 2 ||
              BigInt(event.target) === 0n) return {route: false};
          return {route: true};
        }
        if (kind === 0xffffffaf) {
          const action = coordinator.actions.get(`${event.sim}:${event.actor}`);
          const impact = BigInt(event.target);
          if (!own || !action?.event.manualDrive || action.stopped || action.finalized ||
              actionStates.get(`${event.sim}:${event.actor}`)?.terminal >= 2 ||
              (impact >> 32n) === 0n || (impact & 0xffffffffn) > 15000n)
            return {route: false};
          return {route: true};
        }
        if (kind === DriveCarContactStart) {
          const targetSim = event.target, from = drivePoses.get(event.sim), to = drivePoses.get(targetSim);
          if (!own || !identity.ready || !liveDrive(event.sim, event.actor) ||
              targetSim === event.sim || !playerForSim(targetSim)?.connected ||
              !from || from.source !== event.actor || !to || !liveDrive(targetSim, to.source) ||
              relay.actionStates.get(`${targetSim}:${to.source}`)?.terminal >= 2 ||
              relay.actionStates.get(`${event.sim}:${event.actor}`)?.terminal >= 2)
            return {route: false};
          return {route: true, echo: true, driveContactStart: {
            sourceAction: event.actor, targetSim, targetAction: to.source, at: Date.now()}};
        }
        if (kind === DriveCarContactFinish) {
          const pending = identity.driveContactPending, packed = BigInt(event.target);
          const counter = Number(packed >> 32n), impulseField = Number((packed >> 16n) & 0xffffn);
          const directionField = Number(packed & 0xffffn);
          const impulse = impulseField & 0xfff, angle = directionField & 0xfff;
          const sourceYaw = directionField >> 12, targetYaw = impulseField >> 12;
          const targetSim = pending?.targetSim;
          const from = drivePoses.get(event.sim), to = drivePoses.get(targetSim);
          const now = Date.now(), pair = [event.sim, targetSim].sort().join(':');
          const sourceKey = `${event.sim}:${identity.incarnation}`;
          if (!own || !identity.ready || !pending || now - pending.at > 2000 ||
              event.actor !== pending.targetAction || counter === 0 || impulse < 1 || impulse > 3000 ||
              sourceYaw === 8 || targetYaw === 8 ||
              !liveDrive(event.sim, pending.sourceAction) || !liveDrive(targetSim, pending.targetAction) ||
              !playerForSim(targetSim)?.connected ||
              relay.actionStates.get(`${event.sim}:${pending.sourceAction}`)?.terminal >= 2 ||
              relay.actionStates.get(`${targetSim}:${pending.targetAction}`)?.terminal >= 2 ||
              !from || from.source !== pending.sourceAction || !to || to.source !== pending.targetAction ||
              now - from.at > 2500 || now - to.at > 2500 ||
              distance(from.position, to.position) > 144 ||
              counter <= (driveContactCounters.get(sourceKey) || 0) ||
              now - (driveContacts.get(pair) || 0) < 300)
            return {route: false};
          return {route: true, echo: true, driveContact: {pair, sourceKey, counter, at: now}};
        }
        if (kind === DriveParkStart) {
          const wireRevision = Number(BigInt(event.target) >> 32n);
          const requestedSpace = wireRevision >= 0x80000000;
          const revision = wireRevision & 0x7fffffff;
          const previous = parkedCars.get(event.sim), push = pendingParkPushes.get(event.sim);
          const initial = !previous && revision === 1 &&
            stoppedDrivePoses.get(event.sim)?.source === event.actor &&
            latestDriveActions.get(event.sim) === event.actor &&
            driveTerminalSources.get(event.sim) === event.actor;
          const pushed = previous?.source === event.actor && revision === previous.revision + 1 &&
            push?.parkAction === event.actor;
          if (!own || !identity.ready || revision < 1 || revision > 0xffffffff ||
              (!initial && !pushed) || (requestedSpace && !initial)) return {route: false};
          return {route: !requestedSpace, echo: true, driveParkStart: {
            source: event.actor, revision, x: decodeFloat(BigInt(event.target)), at: Date.now(),
            initial, requestedSpace, start: event, push: pushed ? push : null}};
        }
        if (kind === DriveParkFinish) {
          const pending = identity.driveParkPending;
          if (!own || !pending || Date.now() - pending.at > 2000) return {route: false};
          if (pending.initial && (latestDriveActions.get(event.sim) !== pending.source ||
              driveTerminalSources.get(event.sim) !== pending.source)) return {route: false};
          const y = decodeFloat(BigInt(event.actor)), z = decodeFloat(BigInt(event.actor) >> 32n);
          const fx = decodeFloat(BigInt(event.target)), fz = decodeFloat(BigInt(event.target) >> 32n);
          const position = {x: pending.x, y, z}, forward = {x: fx, z: fz};
          if (![position.x, y, z, fx, fz].every(value => Number.isFinite(value) && Math.abs(value) < 65536) ||
              fx * fx + fz * fz < 0.25 || fx * fx + fz * fz > 2.25) return {error: 'invalid-parked-car-pose'};
          const expected = pending.initial ? stoppedDrivePoses.get(event.sim)?.position :
            pending.push && parkedCars.get(event.sim)?.position;
          if (!expected || distance(position, expected) > (pending.initial ? 100 : 1)) return {route: false};
          if (!pending.initial) {
            const dx = position.x - expected.x, dz = position.z - expected.z;
            const desired = pending.push.delta;
            const desiredLength = Math.hypot(desired.x, desired.z);
            const along = (dx * desired.x + dz * desired.z) / desiredLength;
            const lateral = Math.abs(dx * desired.z - dz * desired.x) / desiredLength;
            const previous = parkedCars.get(event.sim).forward;
            const turn = Math.atan2(fz, fx) - Math.atan2(previous.z, previous.x);
            const wrappedTurn = Math.atan2(Math.sin(turn), Math.cos(turn));
            if (along < -0.02 || along > desiredLength + 0.03 || lateral > 0.06 ||
                Math.hypot(dx, dz) > desiredLength + 0.04 || Math.abs(wrappedTurn) > 0.11) return {route: false};
          }
          // Relay validation and commit run synchronously in receive order. The
          // first accepted finish occupies the stall before the next is checked.
          const granted = pending.requestedSpace && distance(position, expected) <= 25 &&
            ![...parkedCars.values()].some(car => car.inSpace && distance(car.position, position) < 0.64);
          const fallback = pending.requestedSpace && !granted;
          const park = {
            sim: event.sim, source: pending.source, revision: pending.revision,
            position: fallback ? expected : position,
            forward: fallback ? stoppedDrivePoses.get(event.sim).forward : forward,
            initial: pending.initial, inSpace: granted};
          const decision = {route: true, echo: true, drivePark: park};
          if (pending.requestedSpace) {
            const revision = BigInt(park.revision) | (park.inSpace ? 0x80000000n : 0n);
            decision.delivery = [
              {...pending.start, target: String(revision << 32n | encodeFloat(park.position.x))},
              {...event, actor: String(encodeFloat(park.position.y) | encodeFloat(park.position.z) << 32n),
                target: String(encodeFloat(park.forward.x) | encodeFloat(park.forward.z) << 32n)}
            ];
          }
          return decision;
        }
        if (kind === DriveParkPushStart) {
          const park = parkedCars.get(event.target), from = drivePoses.get(event.sim);
          if (!own || !identity.ready || !liveDrive(event.sim, event.actor) || !from ||
              from.source !== event.actor || Date.now() - from.at > 2500 ||
              !park || !playerForSim(event.target)?.connected ||
              distance(from.position, park.position) > 144) return {route: false};
          return {route: true, echo: true, driveParkPushStart: {
            sourceAction: event.actor, parkSim: event.target, parkAction: park.source,
            parkRevision: park.revision, at: Date.now()}};
        }
        if (kind === DriveParkPushFinish) {
          const pending = identity.driveParkPushPending, packed = BigInt(event.target);
          const counter = Number(packed >> 32n), distanceField = Number((packed >> 16n) & 0xffffn);
          const directionField = Number(packed & 0xffffn);
          const distanceCm = distanceField & 0xfff, angle = directionField & 0xfff;
          const targetYaw = directionField >> 12, park = parkedCars.get(pending?.parkSim);
          const movingPose = drivePoses.get(event.sim);
          const now = Date.now(), sourceKey = `${event.sim}:${identity.incarnation}`;
          if (!own || !identity.ready || !pending || now - pending.at > 2000 ||
              event.actor !== pending.parkAction || !park || park.source !== pending.parkAction ||
              park.revision !== pending.parkRevision || !liveDrive(event.sim, pending.sourceAction) ||
              !movingPose || movingPose.source !== pending.sourceAction || now - movingPose.at > 2500 ||
              distance(movingPose.position, park.position) > 144 ||
              !playerForSim(pending.parkSim)?.connected || counter === 0 ||
              distanceField >> 12 !== 0 || targetYaw === 8 || distanceCm < 5 || distanceCm > 50 ||
              counter <= (parkPushCounters.get(sourceKey) || 0) ||
              (pendingParkPushes.has(pending.parkSim) &&
               now - pendingParkPushes.get(pending.parkSim).at < 15000)) return {route: false};
          const radians = angle * (2 * Math.PI / 4096), length = distanceCm / 100;
          return {route: true, echo: true, driveParkPush: {
            parkSim: pending.parkSim, parkAction: pending.parkAction,
            delta: {x: Math.cos(radians) * length, z: Math.sin(radians) * length},
            sourceKey, counter, at: now}};
        }
        if (kind === 0xffffffbc || kind === 0xffffffbe) {
          const action = liveRide(event.sim, event.actor);
          if (!own || !action) return {route: false};
          if (kind === 0xffffffbe) {
            const active = activeRides.get(event.sim);
            return {route: event.target === '0' && active?.source === event.actor &&
              active.driver === action.event.rideDriver, rideExit: true};
          }
          const pending = pendingRides.get(event.sim);
          if (event.target === '0')
            return {route: pending?.source === event.actor, rideCancel: true};
          if (event.target !== action.event.rideDriver || activeRides.has(event.sim) ||
              (pending && pending.source !== event.actor) ||
              !liveDrive(action.event.rideDriver, action.event.rideDriveSource)) return {route: false};
          return {route: true, rideRequest: {driver: action.event.rideDriver,
            driveSource: action.event.rideDriveSource, source: event.actor}};
        }
        if (kind === 0xffffffbd || kind === 0xffffffbf) {
          if (!own || !liveDrive(event.sim, event.actor)) return {route: false};
          const value = BigInt(event.target);
          if (kind === 0xffffffbd && (value !== 1n && value !== 2n)) return {route: false};
          if (kind === 0xffffffbd) {
            const matching = [...pendingRides].filter(([passenger, ride]) =>
              ride.driver === event.sim && ride.driveSource === event.actor && liveRide(passenger, ride.source));
            if (matching.length !== 1) return {route: false};
            return {route: true, echo: true,
              rideResponse: {passenger: matching[0][0], ride: matching[0][1], accepted: value === 1n}};
          }
          if (kind === 0xffffffbf && value > 0xffffffffn) return {route: false};
          return {route: true};
        }
        if (kind === 0xffffffac) {artifact(`events/${event.sim}-${event.actor}.wire`, event.target); return {route: false};}
        if (kind >= 0xffffffa9 && kind <= 0xffffffab) return {error: 'legacy-rng-tape-not-supported'};
        if (kind === 0xffffffb2) {if (BigInt(event.target) > 99999999n) return {error: 'invalid-funds-state'}; return {echo: true, funds: true};}
        if (kind === 0xffffffb3) return relationshipReport(event, identity);
        if (kind === F.LIFECYCLE && !actionStates.has(`${event.sim}:${event.actor}`) && !coordinator.pending.has(`${event.sim}:${event.actor}`)) return {error: 'lifecycle-before-server-admission'};
        return {};
      } catch (error) {return {error: error.status ? error.message : 'authority-validation-error'};}
    },
    accepted(event, decision, routed, recipients) {
      const identity = sessions.get(event.source);
      if (event.eventType === ManualWalkPoseStart) identity.manualWalkPending = decision.manualWalkPending;
      if (event.eventType === ManualWalkPoseFinish) {
        identity.manualWalkPending = null;
        const pose = decision.manualWalkLast, previous = identity.manualWalkLast;
        if (pose) {
          identity.manualWalkLast = pose;
          if (previous?.actor !== pose.actor || previous.gait !== pose.gait || pose.terminal)
            onLog({type: 'manual-walk-pose', sim: event.sim, ...pose, recipients: recipients.length});
        }
      }
      if (routed && decision.rideRequest) pendingRides.set(event.sim, decision.rideRequest);
      if (routed && decision.rideCancel) pendingRides.delete(event.sim);
      if (routed && decision.rideResponse) {
        const {passenger, ride, accepted} = decision.rideResponse;
        pendingRides.delete(passenger);
        if (accepted) activeRides.set(passenger, ride);
      }
      if (routed && decision.rideExit) activeRides.delete(event.sim);
      if (routed && decision.drivePose) drivePoses.set(decision.drivePose.sim, decision.drivePose);
      if (routed && decision.driveStop) {
        const pose = drivePoses.get(decision.driveStop.sim);
        if (pose?.source === decision.driveStop.source) stoppedDrivePoses.set(decision.driveStop.sim, pose);
        drivePoses.delete(decision.driveStop.sim);
        driveTerminalSources.set(decision.driveStop.sim, decision.driveStop.source);
      }
      if (routed && decision.driveContactStart) identity.driveContactPending = decision.driveContactStart;
      if (routed && decision.driveContact) {
        identity.driveContactPending = null;
        driveContacts.set(decision.driveContact.pair, decision.driveContact.at);
        driveContactCounters.set(decision.driveContact.sourceKey, decision.driveContact.counter);
      }
      if (decision.driveParkStart) identity.driveParkPending = decision.driveParkStart;
      if (routed && decision.drivePark) {
        const park = decision.drivePark;
        identity.driveParkPending = null;
        parkedCars.set(park.sim, park);
        stoppedDrivePoses.delete(park.sim);
        if (!park.initial) pendingParkPushes.delete(park.sim);
      }
      if (routed && decision.driveParkPushStart) identity.driveParkPushPending = decision.driveParkPushStart;
      if (routed && decision.driveParkPush) {
        identity.driveParkPushPending = null;
        pendingParkPushes.set(decision.driveParkPush.parkSim, decision.driveParkPush);
        parkPushCounters.set(decision.driveParkPush.sourceKey, decision.driveParkPush.counter);
      }
      if (decision.lamp) {room.lamps.set(event.actor, event); persist();}
      if (decision.placement) {
        identity.buyRevision = BigInt(event.actor);
        room.placements.set(decision.placement.id, decision.placement);
        persist();
      }
      if (decision.walls) {
        const previous = new Map(), walls = room.walls, commit = {order: ++walls.order, event};
        for (const [key, segment] of decision.walls) {
          previous.set(key, walls.segments.get(key));
          walls.segments.set(key, {...segment, commit});
        }
        try {persist();}
        catch (error) {
          for (const [key, segment] of previous) {
            if (segment) walls.segments.set(key, segment);
            else walls.segments.delete(key);
          }
          --walls.order;
          throw error;
        }
        identity.wallRevision = BigInt(event.actor);
      }
      if (decision.buyPresence) identity.buyPresence = event;
      if (decision.clock?.calibrated) control(F.CLOCK_REF, identity.sim, event.actor, decision.clock.ticks, {sessions: [event.source]});
      if (decision.clock && Date.now() - lastClockPersist > 5000) {lastClockPersist = Date.now(); persist();}
      if (decision.ready) {identity.ready = true; identity.restoring = false; persist();}
      if (decision.command) {
        commitAction(event);
      }
      if (decision.deferred) relay.actionStates.set(`${event.sim}:${event.actor}`, {source: event.source, terminal: 0, deferred: true});
      if (decision.rejectAction) {rejectAction(event, decision.rejectAction); finalizeAction(event);}
      if (decision.drained) coordinator.drained(event, event.source, decision.posture);
      if (decision.repair) {
        control(F.REPAIR, decision.repair.sim, decision.repair.sequence, decision.repair.checksum, {sessions: [event.source]});
        const {domains, generation, stateSequence, lastAdmissionOrder} = decision.repair;
        journal({type: 'state-repair', reporter: identity.playerId, sim: decision.repair.sim, revision: decision.repair.sequence,
          domains, generation, stateSequence, lastAdmissionOrder});
      }
      if (decision.inventory) identity.inventory = event;
      if (event.eventType >= 0xffffffa0 && event.eventType <= 0xffffffa2) currentState(identity, event);
      if (decision.checkpoint) {identity.checkpoint = decision.checkpoint; if (!identity.restoring) identity.restoreCheckpoint = null;
        journal({type: 'checkpoint-confirmed', sim: identity.sim, revision: decision.checkpoint.revision}); persist();}
      if (decision.checkpointBusy || decision.checkpointStale) control(F.CHECKPOINT, event.sim, event.actor, 0, {sessions: [event.source]});
      if (routed && decision.relationshipPair) room.relationships.set(decision.relationshipPair, {event, order: ++room.order});
      if (routed && decision.funds) room.funds.set(event.sim, event);
      if (event.eventType === F.LIFECYCLE) {
        coordinator.lifecycle(event);
        if ((BigInt(event.target) & 0xffffffffn) >= 2n) {
          clearRideAction(event.sim, event.actor);
          const pose = drivePoses.get(event.sim);
          if (pose?.source === event.actor) {
            if (latestDriveActions.get(event.sim) === event.actor &&
                !driveTerminalSources.has(event.sim)) stoppedDrivePoses.set(event.sim, pose);
            drivePoses.delete(event.sim);
          }
        }
      }
      if (routed && (decision.relationshipPair || decision.funds || event.eventType === F.LIFECYCLE)) {
        journal({type: 'state-committed', event}); if (decision.relationshipPair || decision.funds) persist();
      }
    },
  };
  const chat = createChatRelay({host, port: chatPort, authenticate});
  relay = createRelay({host, port: eventPort, authoritativePositions: true, authority,
    onReject: diagnostic => onLog({type: 'relay-rejected', reason: diagnostic.reason, session: diagnostic.session}),
    onEvent(event) {chat.observeEvent(event);},
    onConnection(session, connected, identity) {
      onLog({type: 'relay-connection', session, connected, slot: identity?.slot || null});
      if (identity && identity.session === session) {
        identity.connected = connected;
        if (!connected) {identity.retired = true; identity.ready = false; identity.buyPresence = null; clearRidesForSim(identity.sim);
          drivePoses.delete(identity.sim); stoppedDrivePoses.delete(identity.sim); parkedCars.delete(identity.sim);
          latestDriveActions.delete(identity.sim); driveTerminalSources.delete(identity.sim);
          pendingParkPushes.delete(identity.sim); identity.driveContactPending = null;
          identity.driveParkPending = null; identity.driveParkPushPending = null;
          identity.manualWalkPending = null; identity.manualWalkLast = null;
          if (!closed) coordinator.depart(session, identity.sim);}
        room.clock.setActive(room.players.some(player => player.connected)); if (!closed) persistPresence();
      }
      chat.observeConnection(session, connected);
    }});
  configureCoordinator();
  const maintenance = setInterval(() => {
    if (deferredPresenceWrite) persistPresence();
    coordinator.flush();
    for (const action of coordinator.actions.values()) if (!action.finalized && action.stoppedAt && Date.now() - action.stoppedAt > 30000)
      for (const session of action.expected) if (!action.receipts.has(session)) relay.peers.get(session)?.socket?.destroy();
  }, 500); maintenance.unref();
  function sendJson(res, status, data) {const bytes = Buffer.from(JSON.stringify(data)); res.writeHead(status, {'Content-Type': 'application/json; charset=utf-8', 'Content-Length': bytes.length, 'Cache-Control': 'no-store'}); res.end(bytes);}
  async function readBody(req, maximum) {
    const length = Number(req.headers['content-length']);
    if (req.headers['content-length'] !== undefined && (!Number.isSafeInteger(length) || length < 0 || length > maximum)) throw httpError(413, 'request-size-limit');
    const chunks = []; let size = 0; for await (const chunk of req) {size += chunk.length; if (size > maximum) throw httpError(413, 'request-size-limit'); chunks.push(chunk);} return Buffer.concat(chunks);
  }
  function sendBytes(res, bytes, hash) {res.writeHead(200, {'Content-Type': 'application/octet-stream', 'Content-Length': bytes.length, 'X-Content-SHA256': hash, 'Cache-Control': 'no-store'}); res.end(bytes);}
  function resultFor(player, resumeKey) {
    return {protocol: PROTOCOL, roomId: room.roomId, sessionId: room.sessionId, playerId: player.playerId, slot: player.slot,
      incarnation: player.incarnation, token: player.token, resumeKey, connectionNonce: player.connectionNonce,
      name: player.name, eventPort: addresses?.event.port || eventPort, chatPort: addresses?.chat.port || chatPort,
      saveName: room.saveName, worldManifestHash: world.sha256, compatibility: room.compatibility, ...recoveryView(player)};
  }
  const api = http.createServer(async (req, res) => {
    try {
      const rawPath = (req.url || '').split('?')[0];
      if (req.method === 'GET' && rawPath === '/status') return sendJson(res, 200, {protocol: PROTOCOL, eventPort: addresses?.event.port || eventPort,
        chatPort: addresses?.chat.port || chatPort, worldManifestHash: world.sha256, maxPlayers: 2, authority: 'server-clock-claims-checkpoints'});
      const match = /^\/rooms\/([a-zA-Z0-9_-]{1,64})\/(.+)$/.exec(rawPath); if (!match) throw httpError(404, 'endpoint-not-found');
      const roomId = match[1], operation = match[2];
      if (req.method === 'POST' && operation === 'join') {
        let data; try {data = JSON.parse((await readBody(req, 8192)).toString('utf8'));} catch (error) {if (error.status) throw error; throw httpError(400, 'invalid-join-json');}
        // Validate the mode before archiving/resetting any confirmed room.
        if (!data || typeof data !== 'object' || Array.isArray(data)) throw httpError(400, 'invalid-join-json');
        if (data.fresh !== undefined && typeof data.fresh !== 'boolean') throw httpError(400, 'invalid-fresh-mode');
        if (data.resumeKey !== undefined && typeof data.resumeKey !== 'string') throw httpError(400, 'invalid-resume-key');
        if (data.fresh === true && data.resumeKey !== undefined) throw httpError(400, 'conflicting-join-modes');
        const playerName = canonicalPlayerName(data.name);
        if (!playerName || playerName !== data.name) throw httpError(400, 'invalid-player-name');
        const clientCompatibility = compatible(data.compatibility);
        if (coordinator.joinWaiting) throw httpError(409, 'join-in-progress');
        if (expected && !sameCompatibility(expected, clientCompatibility)) throw httpError(409, 'server-compatibility-mismatch');
        if (incompatiblePersistedRoom) {
          if (data.fresh !== true) throw httpError(409, 'persisted-room-incompatible-use-fresh');
          const archive = path.join(storageDirectory, `active-room.incompatible-${Date.now()}-${crypto.randomUUID()}.json`);
          fs.renameSync(stateFile, archive);
          incompatiblePersistedRoom = false;
        }
        if (room) for (const player of room.players) if (!player.connected && !player.retired && Date.now() - player.joinedAt > 15 * 60 * 1000) player.retired = true;
        const active = room?.players.some(player => player.connected || !player.retired);
        if (data.fresh && active) throw httpError(409, 'room-still-active');
        if (!room || (data.fresh && !active)) {
          if ([...relay.peers.values()].some(peer => peer.socket && !peer.socket.destroyed)) throw httpError(409, 'previous-room-is-closing');
          relay.reset(); credentials.clear(); sessions.clear();
          pendingRides.clear(); activeRides.clear(); drivePoses.clear(); driveContacts.clear(); driveContactCounters.clear();
          stoppedDrivePoses.clear(); parkedCars.clear(); pendingParkPushes.clear(); parkPushCounters.clear();
          latestDriveActions.clear(); driveTerminalSources.clear();
          room = makeRoom(roomId, clientCompatibility); configureCoordinator();
        }
        if (room.roomId !== roomId) throw httpError(409, 'another-room-is-active');
        if (!sameCompatibility(room.compatibility, clientCompatibility)) throw httpError(409, 'room-compatibility-mismatch');
        let player, resumeKey, newlyJoined = false;
        if (data.resumeKey !== undefined) {
          if (!/^[a-f0-9]{64}$/.test(data.resumeKey)) throw httpError(401, 'invalid-resume-key');
          const digest = sha256(data.resumeKey);
          player = room.players.find(candidate => candidate.resumeHash === digest);
          if (!player) throw httpError(401, 'unknown-resume-key');
          if (player.connected) throw httpError(409, 'player-already-connected');
          if (!player.checkpoint && player.everSpawned) throw httpError(409, 'no-confirmed-checkpoint');
          if (player.incarnation >= 0xffffffff) throw httpError(409, 'incarnation-limit');
          if (coordinator.resources.size) {
            await waitForJoinCheckpoint(res);
            if (player.connected || player.resumeHash !== digest) throw httpError(409, 'resume-state-changed');
          }
          player.restoreCheckpoint = recoveryCheckpoint(player); player.incarnation++; player.restoring = Boolean(player.restoreCheckpoint);
          chat.clients.get(player.playerId)?.socket?.destroy();
          if (player.token) credentials.delete(player.token); if (player.session) sessions.delete(player.session);
          room.clock.forget(player.playerId); relay.reactivate(player.sim);
          // restoreCheckpoint already captured the last coherent old state.
          // Never merge its transform into a checkpoint of the new incarnation.
          player.inventory = null; player.stateParts = null; player.canonicalState = null;
          // The recovered client never replays old actions. Cancel live roots
          // so all remaining copies settle before the new incarnation is ready.
          stopLiveActionsForJoin();
          control(F.REJOIN, player.sim, player.incarnation, player.restoreCheckpoint?.revision || 0);
        } else {
          if (room.players.length >= 2) throw httpError(409, 'room-full-use-resume-key');
          if (coordinator.resources.size) await waitForJoinCheckpoint(res);
          const slot = room.players.length + 1;
          player = {room, roomId, slot, playerId: String(++nextPlayerId), name: playerName, sim: String(PlayerSimBase + BigInt(slot)), incarnation: 1, checkpoint: null, restoring: false};
          room.players.push(player); newlyJoined = true;
        }
        resumeKey = crypto.randomBytes(32).toString('hex'); player.resumeHash = sha256(resumeKey);
        player.token = crypto.randomBytes(32).toString('hex'); player.connectionNonce = String(crypto.randomInt(1, 0xffffffff));
        player.session = `${player.playerId}-${player.connectionNonce}`; player.joinedAt = Date.now(); player.connected = false; player.retired = false; player.ready = false;
        player.buyPresence = null;
        player.wallRevision = null;
        credentials.set(player.token, player); sessions.set(player.session, player); persist();
        // A client may already have bootstrapped before this slot existed.
        // Announce it before D0 so that client clears its disconnected marker.
        if (newlyJoined) {
          control(F.REJOIN, player.sim, player.incarnation, 0);
          stopLiveActionsForJoin();
        }
        return sendJson(res, 201, resultFor(player, resumeKey));
      }
      const player = authenticateHttp(req, roomId);
      const requestIncarnation = player.incarnation, requestToken = player.token;
      if (req.method === 'POST' && operation === 'leave') {
        player.retired = true; player.ready = false;
        const peer = relay.peers.get(player.session);
        if (peer?.socket && !peer.socket.destroyed) peer.socket.destroy();
        else control(0xffffffad, player.sim, player.incarnation, 0);
        chat.clients.get(player.playerId)?.socket?.destroy(); persist();
        return sendJson(res, 200, {left: true});
      }
      if (req.method === 'GET' && operation === 'recovery') return sendJson(res, 200, recoveryView(player));
      if (req.method === 'GET' && operation === 'world/manifest') return sendJson(res, 200, {saveName: room.saveName, sessionId: room.sessionId, sha256: world.sha256, files: world.files, compatibility: room.compatibility});
      if (req.method === 'GET' && operation.startsWith('world/files/')) {
        let key; try {key = safeRelative(decodeURIComponent(operation.slice(12)));} catch (error) {if (error.status) throw error; throw httpError(400, 'invalid-path-encoding');}
        const entry = world.files.find(file => file.path === key); if (!entry) throw httpError(404, 'world-file-not-found');
        // Disk/AV latency must not block the event relay's heartbeat loop.
        const bytes = await fs.promises.readFile(containedPath(world.root, key));
        if (player.retired || player.incarnation !== requestIncarnation || player.token !== requestToken || room !== player.room)
          throw httpError(401, 'connection-incarnation-expired');
        if (bytes.length !== entry.size || sha256(bytes) !== entry.sha256) throw httpError(503, 'world-baseline-changed');
        return sendBytes(res, bytes, entry.sha256);
      }
      if (operation.startsWith('artifacts/')) {
        let key; try {key = safeRelative(decodeURIComponent(operation.slice(10)));} catch (error) {if (error.status) throw error; throw httpError(400, 'invalid-path-encoding');}
        if (req.method === 'GET') {const {entry, bytes} = room.store.read(key); return sendBytes(res, bytes, entry.sha256);}
        if (req.method === 'PUT') {
          const bytes = await readBody(req, key.endsWith('.package') ?
            (strictPackages ? 2 : 64) * 1024 * 1024 : 4 * 1024 * 1024);
          if (player.retired || player.incarnation !== requestIncarnation || player.token !== requestToken) throw httpError(401, 'connection-incarnation-expired');
          const stored = room.store.put(key, bytes, req.headers['x-content-sha256'], player);
          if (key === `player-${player.slot}-${player.incarnation}.package`) {player.everSpawned = true; persist();}
          return sendJson(res, stored.created ? 201 : 200, {size: stored.size, sha256: stored.sha256});
        }
      }
      throw httpError(404, 'endpoint-not-found');
    } catch (error) {
      if (!res.headersSent) sendJson(res, error.status || 500, {error: error.status ? error.message : 'internal-server-error'}); else res.destroy();
      if (!error.status) onLog({type: 'server-error', message: error.message});
    }
  });
  api.requestTimeout = 120000; api.headersTimeout = 15000;
  async function close() {
    closed = true; clearInterval(maintenance);
    try {
      if (room) {room.clock.setActive(false); persist();}
    } finally {
      for (const peer of relay.peers.values()) peer.socket?.destroy(); for (const peer of chat.clients.values()) peer.socket.destroy();
      await Promise.all([api, relay.server, chat.server].map(server => new Promise(resolve => server.listening ? server.close(resolve) : resolve())));
    }
  }
  async function listen() {
    try {
      const event = await relay.listen(), chatAddress = await chat.listen();
      const httpAddress = await new Promise((resolve, reject) => {api.once('error', reject); api.listen(httpPort, host, () => {api.off('error', reject); resolve(api.address());});});
      addresses = {http: httpAddress, event, chat: chatAddress}; return addresses;
    } catch (error) {await close(); throw error;}
  }
  return {api, relay, chat, listen, close, get room() {return room;}, get coordinator() {return coordinator;}, world};
}
if (require.main === module) {
  const server = createNetworkServer({host: process.env.TS3_SERVER_BIND || '127.0.0.1', httpPort: Number(process.env.TS3_HTTP_PORT || 47649), eventPort: Number(process.env.TS3_EVENT_PORT || 47647), chatPort: Number(process.env.TS3_CHAT_PORT || 47648),
    worldDirectory: process.argv[2] || process.env.TS3_SERVER_WORLD, storageDirectory: process.env.TS3_SERVER_STORAGE || path.resolve(__dirname, '../artifacts/network-server'), onLog: value => console.log(JSON.stringify(value))});
  server.listen().then(addresses => console.log(JSON.stringify({protocol: PROTOCOL, addresses}))).catch(error => {console.error(error.message); process.exitCode = 1;});
}
module.exports = {PROTOCOL, F, createNetworkServer};
