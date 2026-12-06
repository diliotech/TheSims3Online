const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const net = require('node:net');
const {createNetworkServer, F} = require('./network-server');
const {ManualWalkPoseStart, ManualWalkPoseFinish} = require('./event-relay');
const {wireHash, sha256} = require('./network-artifact-store');
const {deriveClaims} = require('./server-wire-claims');
const {LiveBuyPlacement} = require('./live-buy-placements');
const {LiveBuildWalls, currentWallCommits, readWallBatch, saveWalls, restoreWalls} = require('./live-build-walls');

const BASE = 0x5453335000000000n;
const simA = String(BASE + 1n), simB = String(BASE + 2n);
const carA = String(BASE + 0x101n);
const wire = values => values.map(value => {value = String(value); return `${value.length}:${value}`;}).join('');
const revision = count => String((1n << 32n) | BigInt(count));
const compatibility = Object.fromEntries(['game', 'mod', 'bridge', 'overlay', 'content'].map(key => [key, sha256(key)]));
const prefix = 'TS3MultiplayerObservation|TS3MultiplayerObservation.Bootstrap+';
let checks = 0;
function check(actual, expected, label) {assert.deepEqual(actual, expected, label); ++checks;}
function command(target, type, targetType = 'Sim') {
  return wire(['TS3IW4', 'Definition', wire(['Definition', '0']), prefix + type,
    'game', target, targetType, ...Array(7).fill('null'), 'bool', '0', '0']);
}
function connect(port, player) {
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
  return {socket, session, sequence: 0,
    async start() {await new Promise((resolve, reject) => {socket.once('connect', resolve); socket.once('error', reject);});
      check(await this.request(`HELLO ${session} ${player.token}`), 'WELCOME', 'relay greeting'); return this;},
    request(line) {socket.write(line + '\n'); return next();},
  };
}
async function drain(peer) {
  const events = [];
  for (let i = 0; i < 40; ++i) {
    const line = await peer.request('POLL'); if (line === 'NONE') return events;
    const [, source, sequence, type, sim, actor, target] = line.split(' ');
    events.push({type: Number(type), sim, actor, target});
    check(await peer.request(`DELACK ${source} ${sequence}`), 'DELIVERED', 'relay delivery');
  }
  throw Error('unbounded relay queue');
}
async function event(peer, type, sim, actor, target) {
  const sequence = peer.sequence++;
  check(await peer.request(`EVENT ${peer.session} ${sequence} ${type} ${sim} ${actor} ${target}`),
    `ACK ${peer.session} ${sequence}`, 'event acknowledgement');
}
async function run() {
  const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-ride-server-'));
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
    const pa = await connect(addresses.event.port, a).start(), pb = await connect(addresses.event.port, b).start();
    peers.push(pa, pb);
    await drain(pa); await drain(pb);
    for (const [player, peer, sim] of [[a, pa, simA], [b, pb, simB]]) {
      const bytes = Buffer.from('family');
      check((await http(`/rooms/test/artifacts/player-${player.slot}-1.package`, {method: 'PUT', player, bytes})).status, 201, 'spawn artifact');
      await event(peer, 0xffffffd0, sim, player.slot, 1);
      await event(peer, F.READY, sim, 1, 0);
    }
    await drain(pa); await drain(pb);
    const north = [1, 2, 0, 1, 3, 0, 1, 0x12345678, 7, 5, 0];
    const east = [1, 2, 0, 2, 2, 0, 1, 6, 8, 4, 0];
    const removeNorth = [1, 3, 0, 1, 2, 0, 0, 0, 0, 0, 0];
    const wallBody = (sim, id, segments) => wire(['TS3WALL1', sim, id, 100, segments.length, ...segments.flat()]);
    const wallKey = '100:1,2,0:1,3,0';
    const wallEvent = {sim: simA, actor: revision(10)};
    assert.throws(() => readWallBatch(wallBody(simA, wallEvent.actor, [north, removeNorth]), wallEvent, new Map()), /walls-duplicate-segment/);
    assert.throws(() => readWallBatch(wallBody(simA, wallEvent.actor, [[...removeNorth.slice(0, -1), 1]]), wallEvent, new Map()), /walls-removal-descriptor/);
    assert.throws(() => readWallBatch(wallBody(simA, wallEvent.actor, [[128, ...north.slice(1)]]), wallEvent, new Map()), /walls-invalid-coordinate/);
    assert.throws(() => readWallBatch(wallBody(simB, wallEvent.actor, [north]), wallEvent, new Map()), /walls-invalid-identity/);
    async function walls(player, peer, sim, id, segments, encode = wallBody) {
      const body = encode(sim, id, segments), artifact = `/rooms/test/artifacts/actions/walls-${sim}-${id}.wire`;
      const other = player === a ? b : a;
      check((await http(artifact, {method: 'PUT', player: other, bytes: Buffer.from(body)})).status, 403, 'walls upload checks ownership');
      check((await http(artifact, {method: 'PUT', player, bytes: Buffer.from(body)})).status, 201, 'wall batch artifact staged');
      await event(peer, LiveBuildWalls, sim, id, wireHash(body));
      const expected = [{type: LiveBuildWalls, sim, actor: id, target: wireHash(body)}];
      for (const recipient of [pa, pb]) check((await drain(recipient)).filter(item => item.type === LiveBuildWalls), expected,
        'committed batch is delivered in both directions and echoed');
    }
    await walls(a, pa, simA, revision(10), [north, east]);
    check(server.room.walls.segments.size, 2, 'a drag commits both segments');
    await walls(b, pb, simB, revision(4), [removeNorth]);
    const removedWall = server.room.walls.segments.get(wallKey);
    check(removedWall.present, false, 'reversed endpoints replace the same segment with a tombstone');
    check(removedWall.points, removeNorth.slice(0, 6), 'the server preserves source direction');
    check(currentWallCommits(server.room.walls.segments).map(commit => commit.event.actor), [revision(10), revision(4)],
      'replay retains a surviving sibling of a removed segment and preserves commit order across editors');
    await walls(a, pa, simA, revision(11), [[...east.slice(0, 6), 0, 0, 0, 0, 0]]);
    check(currentWallCommits(server.room.walls.segments).map(commit => commit.event.actor), [revision(4), revision(11)],
      'replay drops a batch once all its segments are superseded');
    const snapshot = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const restored = restoreWalls(snapshot, server.room.store);
    check(saveWalls(restored.segments, restored.order), snapshot, 'persisted wall state rebuilds from authenticated artifacts');
    const stale = wallBody(simA, revision(10), [north, east]);
    await event(pa, LiveBuildWalls, simA, revision(10), wireHash(stale));
    check((await drain(pb)).some(item => item.type === LiveBuildWalls), false, 'a stale revision cannot restore removed walls');
    const surfaceBody = (sim, id, cells) => wire(['TS3SURF1', sim, id, 100, cells.length, ...cells.flat()]);
    const surface = (kind, x, z, level, part, words) =>
      [kind, x, z, level, part, ...words, ...new Array(20 - words.length).fill(0)];
    const floor = surface(1, 20, 15, -1, 2, [0x12345678, 10, 20, 0]);
    const ground = surface(2, 20, 15, 0, 0, [0x42a80000]);
    const pond = surface(3, 20, 15, 0, 0, [0x42a00000, 1]);
    const dry = surface(3, 20, 15, 0, 0, [0x429e0000, 0]);
    const paint = surface(4, 120, 159, 0, 0, [0x7cc10f1d, 1, 0x00b2d882, 0, 5, 0x7f00ffff, 0x3f]);
    const erasePaint = surface(4, 120, 159, 0, 0, [0x7cc10f1d, 1, 0x00b2d882, 0, 5]);
    const badSurface = cells => readWallBatch(surfaceBody(simA, wallEvent.actor, cells), wallEvent, new Map());
    assert.throws(() => badSurface([pond, dry]), /surfaces-duplicate-cell/);
    assert.throws(() => badSurface([surface(2, 20, 15, 0, 0, [0x7fc00000])]), /surfaces-invalid-value/);
    assert.throws(() => badSurface([surface(3, 20, 15, 0, 0, [0x42a00000, 2])]), /surfaces-invalid-value/);
    assert.throws(() => badSurface([surface(2, 20, 15, 0, 1, [0])]), /surfaces-invalid-part/);
    assert.throws(() => badSurface([surface(4, 119, 159, 0, 0, [1, 0, 2, 0, 5])]), /surfaces-invalid-paint-run/);
    assert.throws(() => badSurface([surface(4, 120, 159, 0, 0, [1, 0, 2, 0, 1, 256])]), /surfaces-invalid-paint-run/);
    await walls(a, pa, simA, revision(12), [floor, ground, pond, paint], surfaceBody);
    await walls(b, pb, simB, revision(5), [dry, erasePaint], surfaceBody);
    check(server.room.walls.segments.get('100:surface:3:20:15:0:0').words.slice(0, 2),
      dry.slice(5, 7), 'dry water supersedes pond without touching ground or floor');
    check(server.room.walls.segments.get('100:surface:2:20:15:0:0').words[0],
      ground[5], 'ground and water have independent identities');
    const paintKey = '100:surface:4:120:159:0:0:' + paint.slice(5, 9).join(',');
    check(server.room.walls.segments.get(paintKey).words, erasePaint.slice(5),
      'paint erasing supersedes the earlier run by texture key and coordinates');
    const surfaceSnapshot = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const mixed = restoreWalls(surfaceSnapshot, server.room.store);
    check(saveWalls(mixed.segments, mixed.order), surfaceSnapshot, 'mixed wall and surface commits survive replay');
    const recipeKey = [0x1f3f80, 1, 0x044ae110, 0];
    const textured = surface(1, 20, 15, -1, 2,
      [0x12345678, 10, 20, 0, ...new Array(8).fill(0), ...recipeKey, 2]);
    const wallpaper = (x, z, endX, endZ, product) => surface(5, x, z, -1, 0,
      [product, 10, 20, 0, ...new Array(8).fill(0), ...recipeKey, endX, endZ]);
    const firstFace = wallpaper(20, 15, 21, 16, 101);
    const oppositeFace = wallpaper(21, 16, 20, 15, 102);
    assert.throws(() => badSurface([wallpaper(20, 15, 20, 15, 101)]), /surfaces-invalid-wallpaper-face/);
    assert.throws(() => badSurface([wallpaper(20, 15, 128, 16, 101)]), /surfaces-invalid-wallpaper-face/);
    const recipeBody = (sim, id, cells, xml = '<preset><pattern/></preset>') =>
      wire(['TS3SURF2', sim, id, 100, cells.length, ...cells.flat(), 1, ...recipeKey, xml]);
    assert.throws(() => readWallBatch(recipeBody(simA, wallEvent.actor, [floor]), wallEvent, new Map()), /surfaces-invalid-recipe/);
    assert.throws(() => readWallBatch(recipeBody(simA, wallEvent.actor, [textured], '<!DOCTYPE preset><preset/>'), wallEvent, new Map()),
      /surfaces-invalid-recipe/);
    await walls(a, pa, simA, revision(13), [textured, firstFace, oppositeFace], recipeBody);
    check(server.room.walls.segments.get('100:surface:5:20:15:-1:0:21:16').words, firstFace.slice(5),
      'wallpaper keeps the first directed face');
    check(server.room.walls.segments.get('100:surface:5:21:16:-1:0:20:15').words, oppositeFace.slice(5),
      'wallpaper independently keeps the opposite face');
    const recipeSnapshot = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const recipeRestored = restoreWalls(recipeSnapshot, server.room.store);
    check(saveWalls(recipeRestored.segments, recipeRestored.order), recipeSnapshot, 'floor recipe retained with committed material');
    const roof = (pitch, present, localId = 0) => surface(6, 0, 0, 0, 0,
      [0x40000000, 0x40400000, 1, 0x40e00000, 0x41000000, 1, 42, 0, 64, 0, pitch, present, localId]);
    const originalRoof = roof(0x3f000000, 1);
    const removedRoof = roof(0x3f000000, 0);
    const steeperRoof = roof(0x3f400000, 1);
    assert.throws(() => badSurface([originalRoof, removedRoof]), /surfaces-duplicate-cell/);
    assert.throws(() => badSurface([roof(0x7fc00000, 1)]), /surfaces-invalid-roof/);
    assert.throws(() => badSurface([roof(0x3f000000, 1, 87)]), /surfaces-invalid-roof/);
    await walls(a, pa, simA, revision(14), [originalRoof], surfaceBody);
    await walls(a, pa, simA, revision(15), [removedRoof, steeperRoof], surfaceBody);
    const roofKey = cell => '100:surface:6:0:0:0:0:' + cell.slice(5, 16).join(',');
    check(server.room.walls.segments.get(roofKey(originalRoof)).words, removedRoof.slice(5),
      'roof removal supersedes the original geometry');
    const roofSnapshot = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const roofRestored = restoreWalls(roofSnapshot, server.room.store);
    check(roofRestored.segments.get(roofKey(steeperRoof)).words, steeperRoof.slice(5), 'roof pitch survives recovery');
    const structure = (part, type, level = -1) =>
      surface(7, 22, 17, level, part, type ? [100 + type, 1, 0x2dc343f, 0, type] : []);
    const poolPart = structure(0, 3);
    const fountainPart = structure(1, 6);
    const foundationPart = structure(2, 5);
    const deckPart = structure(3, 1);
    const ordinaryFoundation = structure(0, 2, 0);
    const clearedPart = structure(0, 0);
    assert.throws(() => badSurface([structure(4, 3)]), /surfaces-invalid-part/);
    assert.throws(() => badSurface([structure(0, 6, -8)]), /surfaces-invalid-structure-tile/);
    assert.throws(() => badSurface([structure(0, 19)]), /surfaces-invalid-structure-tile/);
    assert.throws(() => badSurface([surface(7, 22, 17, -1, 0, [9])]), /surfaces-invalid-structure-tile/);
    await walls(a, pa, simA, revision(16), [poolPart, fountainPart, foundationPart, deckPart, ordinaryFoundation], surfaceBody);
    await walls(a, pa, simA, revision(17), [clearedPart], surfaceBody);
    const waterSnapshot = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const waterRestored = restoreWalls(waterSnapshot, server.room.store);
    check(waterRestored.segments.get('100:surface:7:22:17:-1:0').words, clearedPart.slice(5),
      'pool removal is retained for its own quadrant');
    check(waterRestored.segments.get('100:surface:7:22:17:-1:1').words, fountainPart.slice(5),
      'the adjoining fountain keeps its product key');
    check(waterRestored.segments.get('100:surface:7:22:17:-1:2').words, foundationPart.slice(5),
      'the adjoining special foundation keeps its product key');
    check(waterRestored.segments.get('100:surface:7:22:17:-1:3').words, deckPart.slice(5),
      'an ordinary deck keeps its product key');
    check(waterRestored.segments.get('100:surface:7:22:17:0:0').words, ordinaryFoundation.slice(5),
      'an ordinary foundation on another level survives pool removal');
    const elevated = surface(8, 20, 15, 1, 0, [0x3f400000]);
    const resetHeight = surface(8, 20, 15, 1, 0, [0x40400000]);
    assert.throws(() => badSurface([surface(8, 20, 15, 0, 0, [0])]), /surfaces-invalid-elevated-vertex/);
    assert.throws(() => badSurface([surface(8, 20, 15, 1, 0, [0x7fc00000])]), /surfaces-invalid-elevated-vertex/);
    assert.throws(() => badSurface([surface(8, 20, 15, 1, 0, [0, 1])]), /surfaces-invalid-elevated-vertex/);
    await walls(a, pa, simA, revision(18), [elevated], surfaceBody);
    await walls(a, pa, simA, revision(19), [resetHeight], surfaceBody);
    const heightSaved = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const heightRestored = restoreWalls(heightSaved, server.room.store);
    check(heightRestored.segments.get('100:surface:8:20:15:1:0').words, resetHeight.slice(5),
      'confirmed foundation elevation survives recovery independently of ground and flooring');
    const poolDepth = surface(9, 22, 17, -1, 0, [0xc0400000]);
    const poolSurface = surface(9, 22, 17, 0, 0, [0x3f400000]);
    const restoredPoolDepth = surface(9, 22, 17, -1, 0, [0xc0000000]);
    assert.throws(() => badSurface([surface(9, 22, 17, -8, 0, [0])]), /surfaces-invalid-water-elevation/);
    assert.throws(() => badSurface([surface(9, 22, 17, 1, 0, [0])]), /surfaces-invalid-water-elevation/);
    assert.throws(() => badSurface([surface(9, 22, 17, -1, 0, [0x7f800000])]), /surfaces-invalid-water-elevation/);
    assert.throws(() => badSurface([surface(9, 22, 17, -1, 1, [0])]), /surfaces-invalid-part/);
    await walls(a, pa, simA, revision(20), [poolPart, poolDepth, poolSurface], surfaceBody);
    await walls(a, pa, simA, revision(21), [clearedPart, restoredPoolDepth], surfaceBody);
    const depthSaved = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const depthRestored = restoreWalls(depthSaved, server.room.store);
    check(depthRestored.segments.get('100:surface:9:22:17:-1:0').words, restoredPoolDepth.slice(5),
      'water removal retains the latest exact depth bits');
    check(depthRestored.segments.get('100:surface:9:22:17:0:0').words, poolSurface.slice(5),
      'water surface and underground depth are distinct vertices');
    const basementMask = surface(10, 22, 17, -1, 0, [11]);
    const basementCleared = surface(10, 22, 17, -1, 0, [0]);
    assert.throws(() => badSurface([surface(10, 22, 17, 0, 0, [1])]), /surfaces-invalid-basement-mask/);
    assert.throws(() => badSurface([surface(10, 22, 17, -1, 0, [16])]), /surfaces-invalid-basement-mask/);
    assert.throws(() => badSurface([surface(10, 22, 17, -1, 0, [0, 1])]), /surfaces-invalid-basement-mask/);
    await walls(a, pa, simA, revision(22), [basementMask], surfaceBody);
    await walls(a, pa, simA, revision(23), [basementCleared], surfaceBody);
    const basementSaved = JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order)));
    const basementRestored = restoreWalls(basementSaved, server.room.store);
    check(basementRestored.segments.get('100:surface:10:22:17:-1:0').words, basementCleared.slice(5),
      'basement mask removal survives recovery independently of pool and floor state');
    const stair = (group, part, words = []) => surface(11, 0, 0, 0, part, [group, ...words]);
    const stairTop = stair(42, 0, [1, 1000, 0, 0x319e4f1d, 0, ...Array(12).fill(0), 2, 0x41a00000]);
    const stairBottom = stair(42, 1, [0x41700000, 1, 0x41900000, 0x41700000, 0]);
    const removedStair = [stair(42, 0), stair(42, 1)];
    assert.throws(() => badSurface([stairTop]), /stairs/);
    assert.throws(() => badSurface([stairTop, stair(43, 1, stairBottom.slice(6))]), /stairs/);
    assert.throws(() => badSurface([stairTop, stairBottom, stairBottom]), /surfaces-duplicate-cell|stairs/);
    assert.throws(() => badSurface([stairTop, stair(42, 1, [0x7fc00000, 1, 0x41900000, 0x41700000, 0])]), /stairs/);
    assert.throws(() => badSurface([stairTop, stair(42, 1, [0x41700000, 0x3f800000, 0x41900000, 0x41700000, 0])]), /stairs/);
    assert.throws(() => badSurface([removedStair[0], stairBottom]), /stairs/);
    await walls(a, pa, simA, revision(24), [stairTop, stairBottom], surfaceBody);
    await walls(a, pa, simA, revision(25), removedStair, surfaceBody);
    const stairsRemoved = restoreWalls(JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order))),
      server.room.store);
    const stairParts = values => [...values].filter(item => item.kind === 11).sort((left, right) => left.part - right.part);
    check(stairParts(stairsRemoved.segments.values()).map(item => item.words), removedStair.map(part => part.slice(5)),
      'the removed modular stair retains both tombstones across reconnect');
    await walls(a, pa, simA, revision(26), [stairTop, stairBottom], surfaceBody);
    const stairsRestored = restoreWalls(JSON.parse(JSON.stringify(saveWalls(server.room.walls.segments, server.room.walls.order))),
      server.room.store);
    check(stairParts(stairsRestored.segments.values()).map(item => item.words), [stairTop, stairBottom].map(part => part.slice(5)),
      'restoring the modular stair replaces both tombstones with the same group and recipe');
    const railing = (parent, group, part, words = []) => surface(12, 0, 0, 0, part, [parent, group, ...words]);
    const railProduct = [761134564, 964290928, 80052483, 0];
    const finishes = [1190572537, 2953420412, 54137909, 0, 3565892708, 1423287777, 54137909, 0,
      1848756426, 2427777170, 72016144, 0];
    const railingFirst = railing(42, 1819723230, 0, [1, ...railProduct, 0x420c0000, 0x41e80000, 1,
      ...finishes.slice(0, 10)]);
    const railingSecond = railing(42, 1819723230, 1, finishes.slice(10));
    const removedRailing = [railing(42, 1819723230, 0), railing(42, 1819723230, 1)];
    assert.throws(() => badSurface([railingFirst]), /stair-railings-pair/);
    assert.throws(() => badSurface([railingFirst, railing(43, 1819723230, 1, finishes.slice(10))]),
      /stair-railings-pair/);
    assert.throws(() => badSurface([railingFirst, railingSecond, railingSecond]), /stair-railings-duplicate/);
    assert.throws(() => badSurface([railingFirst, railing(42, 1819723230, 1, [...finishes.slice(10), 1])]),
      /stair-railings-recipe/);
    assert.throws(() => badSurface([removedRailing[0], railingSecond]), /stair-railings-removal/);
    const invalidAnchor = railing(42, 1819723230, 0, [1, ...railProduct, 0x7fc00000, 0x41e80000, 1]);
    assert.throws(() => badSurface([invalidAnchor, railingSecond]), /stair-railings-recipe/);
    await walls(a, pa, simA, revision(27), [railingFirst, railingSecond], surfaceBody);
    await walls(a, pa, simA, revision(28), removedRailing, surfaceBody);
    const railParts = values => [...values].filter(item => item.kind === 12).sort((left, right) => left.part - right.part);
    const restoreRailings = () => restoreWalls(JSON.parse(JSON.stringify(
      saveWalls(server.room.walls.segments, server.room.walls.order))), server.room.store);
    check(railParts(restoreRailings().segments.values()).map(item => item.words), removedRailing.map(part => part.slice(5)),
      'removing the rails retains both tombstones for the same parent stair');
    await walls(a, pa, simA, revision(29), [railingFirst, railingSecond], surfaceBody);
    const restoredRailings = restoreRailings();
    check(railParts(restoredRailings.segments.values()).map(item => item.words),
      [railingFirst, railingSecond].map(part => part.slice(5)),
      'restoring automatic rails keeps both resource and finish halves');
    check(stairParts(restoredRailings.segments.values()).map(item => item.words),
      [stairTop, stairBottom].map(part => part.slice(5)), 'rail updates leave the compatible base stair untouched');
    const objectId = String(0x5453420000000123n);
    for (const update of [
      {revision: 31, player: a, peer: pa, sim: simA, mode: 'new', angle: [1, 0, 0], color: '<style>blue</style>', x: 10},
      {revision: 32, player: a, peer: pa, sim: simA, mode: 'new', angle: [0, 0, 1], color: '<style>red</style>', x: 11},
      {revision: 33, player: b, peer: pb, sim: simB, mode: 'remove', angle: [0, 0, 1], color: '', x: 11},
    ]) {
      const id = revision(update.revision);
      const body = wire(['TS3BUY1', update.sim, id, objectId, 100, update.mode, 832458525, 0, 1000, 0,
        update.x, 0, 30, ...update.angle, update.color]);
      const artifact = `/rooms/test/artifacts/actions/buy-${update.sim}-${id}.wire`;
      const other = update.player === a ? b : a;
      check((await http(artifact, {method: 'PUT', player: other, bytes: Buffer.from(body)})).status, 403,
        'cannot submit placement as another player');
      check((await http(artifact, {method: 'PUT', player: update.player, bytes: Buffer.from(body)})).status, 201,
        'placement artifact owned by player');
      await event(update.peer, LiveBuyPlacement, update.sim, id, wireHash(body));
      for (const peer of [pa, pb])
        check((await drain(peer)).filter(item => item.type === LiveBuyPlacement),
          [{type: LiveBuyPlacement, sim: update.sim, actor: id, target: wireHash(body)}],
          'placement revision reaches both clients');
      check((await http(artifact, {player: other})).status, 200, 'other player can fetch placement state');
      check(server.room.placements.get(objectId)?.mode, update.mode, 'canonical placement replaces earlier revision');
    }
    const delayedId = revision(34);
    const delayedUpdate = wire(['TS3BUY1', simA, delayedId, objectId, 100, 'new', 832458525, 0, 1000, 0,
      12, 0, 30, 0, 0, 1, '<style>red</style>']);
    check((await http(`/rooms/test/artifacts/actions/buy-${simA}-${delayedId}.wire`,
      {method: 'PUT', player: a, bytes: Buffer.from(delayedUpdate)})).status, 201, 'delayed placement upload');
    await event(pa, LiveBuyPlacement, simA, delayedId, wireHash(delayedUpdate));
    check((await drain(pb)).some(item => item.type === LiveBuyPlacement), false, 'late update cannot restore a removed object');
    check(server.room.placements.get(objectId)?.mode, 'remove', 'room retains removal record');
    const batch = [];
    for (let index = 0; index < 3; index++) {
      const id = revision(35 + index), removed = String(2000 + index);
      const body = wire(['TS3BUY1', simA, id, removed, 100, 'remove', 832458525, 0, 1000, 0,
        12 + index, 0, 30, 0, 0, 1, '']);
      check((await http(`/rooms/test/artifacts/actions/buy-${simA}-${id}.wire`,
        {method: 'PUT', player: a, bytes: Buffer.from(body)})).status, 201, 'batch removal payload');
      await event(pa, LiveBuyPlacement, simA, id, wireHash(body));
      batch.push(id);
      check(server.room.placements.get(removed)?.mode, 'remove', 'individual removal is retained');
    }
    check((await drain(pb)).filter(item => item.type === LiveBuyPlacement).map(item => item.actor), batch,
      'all objects in a batch deletion are delivered in order');
    await drain(pa);
    async function propose(player, peer, sim, count, target, type, targetType) {
      const id = revision(count), body = command(target, type, targetType), checksum = wireHash(body);
      const claims = [...deriveClaims(body, sim)];
      const upload = async (suffix, bytes) => http(`/rooms/test/artifacts/actions/${sim}-${id}.${suffix}`,
        {method: 'PUT', player, bytes: Buffer.from(bytes)});
      check((await upload('wire', body)).status, 201, 'command artifact');
      check((await upload('claims', wire(['TS3CLAIM1', sim, id, checksum, claims.length, ...claims]))).status, 201, 'claim artifact');
      await event(peer, F.COMMAND, sim, id, checksum);
      return id;
    }
    const presence = 0xffffffd8;
    await event(pa, presence, simA, revision(40), '1');
    check((await drain(pb)).filter(item => item.type === presence).map(item => item.target), ['1'],
      'buy presence blocks the target on the other client');
    const blocked = await propose(b, pb, simB, 91, simA, 'Friendly');
    check((await drain(pa)).some(item => item.type === F.COMMAND && item.actor === blocked), false,
      'server does not admit an interaction with a Sim in Buy mode');
    await drain(pb);
    await event(pa, presence, simA, revision(41), '0');
    check((await drain(pb)).filter(item => item.type === presence).map(item => item.target), ['0'],
      'leaving buy clears presence on the other client');
    await event(pa, presence, simA, revision(42), '2');
    check((await drain(pb)).filter(item => item.type === presence).map(item => item.target), ['2'],
      'build presence is distinct from buy presence');
    const buildBlocked = await propose(b, pb, simB, 92, simA, 'Friendly');
    check((await drain(pa)).some(item => item.type === F.COMMAND && item.actor === buildBlocked), false,
      'server does not admit an interaction with a Sim in Build mode');
    await drain(pb);
    await event(pa, presence, simA, revision(43), '0');
    check((await drain(pb)).filter(item => item.type === presence).map(item => item.target), ['0'],
      'leaving build clears presence');
    const walkFrames = events => events.filter(item => item.type === ManualWalkPoseStart || item.type === ManualWalkPoseFinish);
    const walkHeader = (sequence, terminal = false) => (BigInt(sequence) | (terminal ? 0x80000000n : 0n)) << 32n;
    const walkStart = (source, header) => event(pa, ManualWalkPoseStart, simA, source, header | 0x43988000n);
    const walkFinish = (header, gait) => event(pa, ManualWalkPoseFinish, simA, 0x4400800042940000n, header | (BigInt(gait) << 16n));
    await walkStart(revision(93), walkHeader(1));
    await walkFinish(walkHeader(1), 1);
    check(walkFrames(await drain(pb)), [], 'poses require an admitted walking action');
    const walk = await propose(a, pa, simA, 94, simA, 'ManualWalk');
    check((await drain(pa)).some(item => item.type === F.COMMAND && item.actor === walk), true, 'walk admitted locally');
    check((await drain(pb)).some(item => item.type === F.COMMAND && item.actor === walk), true, 'walk admitted remotely');
    await walkStart(walk, walkHeader(2));
    check(walkFrames(await drain(pb)), [], 'incomplete pose stays on the server');
    await walkFinish(walkHeader(3), 1);
    check(walkFrames(await drain(pb)), [], 'unmatched sequence never reaches the replica');
    for (let sequence = 4; sequence <= 36; ++sequence) {
      await walkStart(walk, walkHeader(sequence));
      await walkFinish(walkHeader(sequence), 3);
    }
    check(walkFrames(await drain(pb)).map(item => item.target), [
      String(walkHeader(36) | 0x43988000n), String(walkHeader(36) | (3n << 16n))
    ], 'relay retains latest complete pose, including stair gait');
    await walkStart(walk, walkHeader(37));
    await walkFinish(walkHeader(37), 4);
    const [, walkSession, walkSequence, walkType] = (await pb.request('POLL')).split(' ');
    check(Number(walkType), ManualWalkPoseStart, 'client has polled the first half');
    check(await pb.request(`DELACK ${walkSession} ${walkSequence}`), 'DELIVERED', 'bridge acks before simulator consumes the first half');
    for (let sequence = 38; sequence <= 40; ++sequence) {
      await walkStart(walk, walkHeader(sequence));
      await walkFinish(walkHeader(sequence), 4);
    }
    check(walkFrames(await drain(pb)).map(item => item.target), [
      String(walkHeader(37) | (4n << 16n)), String(walkHeader(40) | 0x43988000n), String(walkHeader(40) | (4n << 16n))
    ], 'first acknowledged before the simulator pump keeps its matching second half');
    await walkStart(walk, walkHeader(41));
    await walkFinish(walkHeader(41), 4);
    await walkStart(walk, walkHeader(42, true));
    await walkFinish(walkHeader(42, true), 0);
    await walkStart(walk, walkHeader(43));
    await walkFinish(walkHeader(43), 1);
    check(walkFrames(await drain(pb)).map(item => item.target), [
      String(walkHeader(42, true) | 0x43988000n), String(walkHeader(42, true))
    ], 'final sample supersedes unsent movement and rejects later samples for that action');
    check(walkFrames(await drain(pa)), [], 'owner receives no pose echo');
    await event(pa, F.LIFECYCLE, simA, walk, (1n << 32n) | 2n);
    await drain(pa); await drain(pb);
    await event(pa, F.DRAIN, simA, walk, (1n << 32n) | 1n);
    await event(pb, F.DRAIN, simA, walk, (2n << 32n) | 1n);
    await drain(pa); await drain(pb);
    const drive = await propose(a, pa, simA, 100, simA, 'ManualDrive');
    check((await drain(pa)).some(item => item.type === F.COMMAND && item.actor === drive), true, 'driver admitted locally');
    check((await drain(pb)).some(item => item.type === F.COMMAND && item.actor === drive), true, 'driver admitted remotely');
    const ride = await propose(b, pb, simB, 100, carA, 'RideAlongCar', 'CarOwnable');
    check((await drain(pa)).some(item => item.type === F.COMMAND && item.actor === ride), true, 'car-targeted ride admitted remotely');
    check((await drain(pb)).some(item => item.type === F.COMMAND && item.actor === ride), true, 'car-targeted ride admitted locally');

    await event(pa, 0xffffffbd, simA, drive, 1);
    check((await drain(pb)).some(item => item.type === 0xffffffbd), false, 'unrequested ride cannot be accepted');
    check((await drain(pa)).some(item => item.type === 0xffffffbd), false, 'unrequested ride has no driver echo');
    await event(pb, 0xffffffbc, simB, ride, simB);
    check((await drain(pa)).some(item => item.type === 0xffffffbc), false, 'request cannot change driver');
    await event(pb, 0xffffffbc, simB, ride, simA);
    check((await drain(pa)).some(item => item.type === 0xffffffbc), true, 'request reaches driver');
    await drain(pb);
    await event(pa, 0xffffffbd, simA, drive, 1);
    const approvedForPassenger = (await drain(pb)).filter(item => item.type === 0xffffffbd);
    const approvedForDriver = (await drain(pa)).filter(item => item.type === 0xffffffbd);
    check(approvedForPassenger.map(item => item.target), ['1'], 'server approval reaches passenger');
    check(approvedForDriver.map(item => item.target), ['1'], 'same server approval echoes to driver');
    await event(pa, 0xffffffbd, simA, drive, 1);
    check((await drain(pb)).some(item => item.type === 0xffffffbd), false, 'approval cannot be repeated');
    check((await drain(pa)).some(item => item.type === 0xffffffbd), false, 'repeated approval has no driver echo');
    await event(pb, 0xffffffbe, simB, ride, 0);
    check((await drain(pa)).some(item => item.type === 0xffffffbe), true, 'approved passenger may exit');
    await drain(pb);
    await event(pb, 0xffffffbe, simB, ride, 0);
    check((await drain(pa)).some(item => item.type === 0xffffffbe), false, 'exit cannot be repeated');
    await event(pb, 0xffffffbc, simB, ride, simA);
    await drain(pa); await drain(pb);
    await event(pb, 0xffffffbc, simB, ride, 0);
    await drain(pa); await drain(pb);
    await event(pa, 0xffffffbd, simA, drive, 2);
    check((await drain(pb)).some(item => item.type === 0xffffffbd), false, 'cancelled request cannot be refused');
    check((await drain(pa)).some(item => item.type === 0xffffffbd), false, 'cancelled request has no driver echo');
    await event(pb, 0xffffffbc, simB, ride, simA);
    await drain(pa); await drain(pb);
    await event(pa, 0xffffffbd, simA, drive, 2);
    check((await drain(pb)).filter(item => item.type === 0xffffffbd).map(item => item.target), ['2'], 'refusal reaches passenger');
    check((await drain(pa)).filter(item => item.type === 0xffffffbd).map(item => item.target), ['2'], 'refusal echoes to driver');
    await event(pb, 0xffffffbe, simB, ride, 0);
    check((await drain(pa)).some(item => item.type === 0xffffffbe), false, 'refused passenger cannot exit as occupant');
    console.log(`Drive ride server: ${checks} transport assertions passed`);
  } finally {
    for (const peer of peers) peer.socket.destroy();
    await server.close();
    if (path.dirname(temporary) === os.tmpdir()) fs.rmSync(temporary, {recursive: true, force: true});
  }
}
run().catch(error => {console.error(error); process.exitCode = 1;});
