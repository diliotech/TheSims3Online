const {httpError, wireTokens} = require('./network-artifact-store');

const LiveBuildWalls = 0xffffffd9;
const maxBatchSegments = 512;
const maxRoomSegments = 16384;
const fieldsPerSegment = 11;
const fieldsPerSurface = 25;
const maxFloorRecipes = 16;

function integer(text, minimum, maximum, error) {
  if (!/^(?:0|-?[1-9]\d{0,9})$/.test(text)) throw httpError(422, error);
  const value = Number(text);
  if (value < minimum || value > maximum) throw httpError(422, error);
  return value;
}

function readWallBatch(payload, event, previous) {
  const fields = wireTokens(payload, 6 + fieldsPerSurface * maxBatchSegments + 5 * maxFloorRecipes);
  const [version, sim, revision, lot, countText] = fields;
  if (!['TS3WALL1', 'TS3SURF1', 'TS3SURF2'].includes(version) || sim !== event.sim || revision !== event.actor ||
      !/^[1-9]\d{0,19}$/.test(lot) || BigInt(lot) > 0xffffffffffffffffn)
    throw httpError(422, 'walls-invalid-identity');
  const count = integer(countText, 1, maxBatchSegments, 'walls-invalid-count');
  if (version === 'TS3SURF1') return readSurfaceCells(fields, lot, count, previous);
  if (version === 'TS3SURF2') {
    const end = 5 + fieldsPerSurface * count;
    const cells = readSurfaceCells(fields.slice(0, end), lot, count, previous);
    verifyFloorRecipes(fields.slice(end), cells);
    return cells;
  }
  if (fields.length !== 5 + fieldsPerSegment * count) throw httpError(422, 'walls-invalid-length');

  const segments = new Map();
  let added = 0;
  for (let offset = 5; offset < fields.length; offset += fieldsPerSegment) {
    const points = fields.slice(offset, offset + 6).map(value => integer(value, -128, 127, 'walls-invalid-coordinate'));
    const start = points.slice(0, 3).join(','), end = points.slice(3).join(',');
    if (start === end) throw httpError(422, 'walls-identical-endpoints');
    const key = `${lot}:${start < end ? `${start}:${end}` : `${end}:${start}`}`;
    if (segments.has(key)) throw httpError(422, 'walls-duplicate-segment');
    const present = integer(fields[offset + 6], 0, 1, 'walls-invalid-presence') === 1;
    const descriptor = fields.slice(offset + 7, offset + 11)
      .map(value => integer(value, 0, 0xffffffff, 'walls-invalid-descriptor'));
    if (!present && descriptor.some(value => value !== 0)) throw httpError(422, 'walls-removal-descriptor');
    // Endpoint order can encode a side. Canonicalize only the lookup key.
    segments.set(key, {lot, points, present, descriptor});
    if (!previous.has(key)) added++;
  }
  if (previous.size + added > maxRoomSegments) throw httpError(422, 'walls-room-limit');
  return segments;
}

function verifyFloorRecipes(fields, cells) {
  const count = integer(fields[0] || '', 0, maxFloorRecipes, 'surfaces-invalid-recipe-count');
  if (fields.length !== 1 + 5 * count) throw httpError(422, 'surfaces-invalid-recipe-length');
  const expected = new Set([...cells.values()].filter(cell => (cell.kind === 1 || cell.kind === 5) && cell.words[14] === 0x044ae110 &&
    !cell.words.slice(4, 12).some(Boolean)).map(cell => cell.words.slice(12, 16).join(',')));
  for (let offset = 1; offset < fields.length; offset += 5) {
    const key = fields.slice(offset, offset + 4).map(value => integer(value, 0, 0xffffffff, 'surfaces-invalid-recipe-key'));
    const xml = fields[offset + 4];
    if (!expected.delete(key.join(',')) || !xml.trimStart().startsWith('<') || xml.length > 32768 ||
        xml.includes('<!') || xml.includes('\0')) throw httpError(422, 'surfaces-invalid-recipe');
  }
  if (expected.size) throw httpError(422, 'surfaces-missing-recipe');
}

function readSurfaceCells(fields, lot, count, previous) {
  if (fields.length !== 5 + fieldsPerSurface * count) throw httpError(422, 'surfaces-invalid-length');
  const cells = new Map();
  const stairs = new Map();
  const railings = new Map();
  let added = 0;
  for (let offset = 5; offset < fields.length; offset += fieldsPerSurface) {
    const kind = integer(fields[offset], 1, 12, 'surfaces-invalid-kind');
    const x = integer(fields[offset + 1], 0, kind === 4 ? 508 : 127, 'surfaces-invalid-coordinate');
    const z = integer(fields[offset + 2], 0, kind === 4 ? 508 : 127, 'surfaces-invalid-coordinate');
    const level = integer(fields[offset + 3], -128, 127, 'surfaces-invalid-level');
    const part = integer(fields[offset + 4], 0, kind === 1 ? 7 : kind === 7 ? 3 : kind >= 11 ? 1 : 0, 'surfaces-invalid-part');
    if (kind !== 1 && kind !== 5 && kind !== 7 && kind !== 8 && kind !== 9 && kind !== 10 && level !== 0)
      throw httpError(422, 'surfaces-invalid-level');
    const words = fields.slice(offset + 5, offset + fieldsPerSurface)
      .map(value => integer(value, 0, 0xffffffff, 'surfaces-invalid-value'));
    if (kind === 1 && (words[16] > 3 || words.slice(17).some(Boolean)))
      throw httpError(422, 'surfaces-invalid-value');
    if ((kind === 2 || kind === 3) && ((words[0] & 0x7f800000) === 0x7f800000 ||
        words.slice(2).some(Boolean) || words[1] > (kind === 2 ? 0 : 1)))
      throw httpError(422, 'surfaces-invalid-value');
    let key = `${lot}:surface:${kind}:${x}:${z}:${level}:${part}`;
    if (kind === 4) {
      const length = words[4], tail = length % 4;
      const used = Math.ceil(length / 4);
      if (x % 60 || length < 1 || length > 60 || x + length > 509 || !words.slice(0, 4).some(Boolean) ||
          words.slice(5 + used).some(Boolean) || (tail && (words[4 + used] >>> (tail * 8)) !== 0))
        throw httpError(422, 'surfaces-invalid-paint-run');
      key += ':' + words.slice(0, 4).join(',');
    }
    if (kind === 5) {
      const [endX, endZ, reservedA, reservedB] = words.slice(16);
      if (endX > 127 || endZ > 127 || (x === endX && z === endZ) || reservedA || reservedB)
        throw httpError(422, 'surfaces-invalid-wallpaper-face');
      key += `:${endX}:${endZ}`;
    }
    if (kind === 6) {
      const bytes = Buffer.alloc(44);
      for (let index = 0; index < 11; index++) bytes.writeUInt32LE(words[index], index * 4);
      const [ax, az, bx, bz, pitch] = [0, 4, 12, 16, 40].map(offset => bytes.readFloatLE(offset));
      if (x || z || words[2] > 127 || words[5] !== words[2] ||
          ![ax, az, bx, bz].every(value => value >= -4 && value <= 132) || (ax === bx && az === bz) ||
          !(words[6] || words[7]) || !words[8] || !(pitch >= 0 && pitch <= 4) ||
          words[11] > 1 || words.slice(12).some(Boolean))
        throw httpError(422, 'surfaces-invalid-roof');
      key += ':' + words.slice(0, 11).join(',');
    }
    if (kind === 7) {
      const structure = words[4];
      if (level < -7 || level > 5 || words.slice(5).some(Boolean) ||
          (structure === 0 ? words.slice(0, 4).some(Boolean) :
            (![1, 2, 3, 5, 6].includes(structure) || !(words[0] || words[1]) || !words[2])))
        throw httpError(422, 'surfaces-invalid-structure-tile');
    }
    if (kind === 8 && (level < 1 || level > 5 || (words[0] & 0x7fffffff) > 0x45800000 ||
        words[0] === 0x80000000 || words.slice(1).some(Boolean)))
      throw httpError(422, 'surfaces-invalid-elevated-vertex');
    if (kind === 9 && (level < -7 || level > 0 || (words[0] & 0x7fffffff) > 0x45800000 ||
        words[0] === 0x80000000 || words.slice(1).some(Boolean)))
      throw httpError(422, 'surfaces-invalid-water-elevation');
    if (kind === 10 && (level < -7 || level >= 0 || words[0] > 15 || words.slice(1).some(Boolean)))
      throw httpError(422, 'surfaces-invalid-basement-mask');
    if (kind === 11) {
      const group = words[0];
      if (x || z || level || !group) throw httpError(422, 'surfaces-invalid-stairs-identity');
      let pair = stairs.get(group);
      if (!pair) { pair = []; stairs.set(group, pair); }
      if (pair[part]) throw httpError(422, 'surfaces-invalid-stairs-duplicate');
      pair[part] = words;
      key += ':' + group;
    }
    if (kind === 12) {
      const [parent, railing] = words;
      if (x || z || level || !parent || !railing) throw httpError(422, 'surfaces-invalid-stair-railings-identity');
      const id = `${parent}:${railing}`;
      let pair = railings.get(id);
      if (!pair) { pair = []; railings.set(id, pair); }
      if (pair[part]) throw httpError(422, 'surfaces-invalid-stair-railings-duplicate');
      pair[part] = words;
      key += ':' + id;
    }
    if (cells.has(key)) throw httpError(422, 'surfaces-duplicate-cell');
    cells.set(key, {lot, kind, x, z, level, part, words});
    if (!previous.has(key)) added++;
  }
  for (const [top, bottom] of stairs.values()) {
    if (!top || !bottom) throw httpError(422, 'surfaces-invalid-stairs-pair');
    if (top[1] === 0) {
      if (top.slice(2).some(Boolean) || bottom.slice(1).some(Boolean))
        throw httpError(422, 'surfaces-invalid-stairs-removal');
      continue;
    }
    const topLevel = bottom[2] | 0, bottomLevel = bottom[5] | 0;
    const [topX, topZ, bottomX, bottomZ] = [top[19], bottom[1], bottom[3], bottom[4]];
    if (top[1] !== 1 || !(top[2] || top[3]) || !top[4] || ![0, 2, 4, 6].includes(top[18]) ||
        [topX, topZ, bottomX, bottomZ].some(value => value > 0x43000000) ||
        (topX === bottomX && topZ === bottomZ) || topLevel < -7 || topLevel > 5 ||
        bottomLevel < -7 || bottomLevel > topLevel || topLevel - bottomLevel > 1 ||
        bottom.slice(6).some(Boolean)) throw httpError(422, 'surfaces-invalid-stairs-recipe');
  }
  for (const [first, second] of railings.values()) {
    if (!first || !second) throw httpError(422, 'surfaces-invalid-stair-railings-pair');
    if (first[2] === 0) {
      if (first.slice(3).some(Boolean) || second.slice(2).some(Boolean))
        throw httpError(422, 'surfaces-invalid-stair-railings-removal');
      continue;
    }
    const level = first[9] | 0;
    if (first[2] !== 1 || !(first[3] || first[4]) || !first[5] ||
        first[7] > 0x43000000 || first[8] > 0x43000000 || level < -7 || level > 5 ||
        second.slice(4).some(Boolean))
      throw httpError(422, 'surfaces-invalid-stair-railings-recipe');
  }
  if (previous.size + added > maxRoomSegments) throw httpError(422, 'walls-room-limit');
  return cells;
}

function currentWallCommits(segments) {
  const commits = new Map();
  for (const segment of segments.values()) commits.set(segment.commit.order, segment.commit);
  return [...commits.values()].sort((a, b) => a.order - b.order);
}

function saveWalls(segments, order) {
  return {order, commits: currentWallCommits(segments), segments: [...segments].map(([key, segment]) =>
    [key, segment.commit.order])};
}

function restoreWalls(snapshot, store) {
  const segments = new Map();
  if (!snapshot) return {order: 0, segments};
  if (!Number.isSafeInteger(snapshot.order) || snapshot.order < 0 ||
      !Array.isArray(snapshot.commits) || !Array.isArray(snapshot.segments) || snapshot.segments.length > maxRoomSegments)
    throw Error('Invalid persisted wall state.');
  const commits = new Map();
  for (const commit of snapshot.commits) {
    const {order, event} = commit;
    if (!Number.isSafeInteger(order) || order < 1 || order > snapshot.order || commits.has(order) ||
        event?.eventType !== LiveBuildWalls || !/^[1-9]\d{0,19}$/.test(event.sim) || !/^[1-9]\d{0,19}$/.test(event.actor))
      throw Error('Invalid persisted wall commit.');
    const artifact = store.read(`actions/walls-${event.sim}-${event.actor}.wire`);
    if (artifact.entry.checksum !== event.target) throw Error('Persisted wall commit checksum differs.');
    commits.set(order, {commit, segments: readWallBatch(artifact.bytes.toString('utf8'), event, new Map())});
  }
  for (const [key, order] of snapshot.segments) {
    const stored = commits.get(order), segment = stored?.segments.get(key);
    if (!segment || segments.has(key)) throw Error('Missing or duplicate persisted wall segment.');
    segments.set(key, {...segment, commit: stored.commit});
  }
  return {order: snapshot.order, segments};
}

module.exports = {LiveBuildWalls, readWallBatch, currentWallCommits, saveWalls, restoreWalls};
