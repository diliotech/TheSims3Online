const {httpError, wireTokens} = require('./network-artifact-store');

const LiveBuyPlacement = 0xffffffd7;
const maxId = (1n << 64n) - 1n;
function unsigned(text, max = maxId) {
  if (!/^(0|[1-9]\d{0,19})$/.test(text) || BigInt(text) > max)
    throw httpError(422, 'buy-placement-invalid-integer');
  return BigInt(text);
}

function validCoordinate(value) {
  return typeof value === 'string' && /^-?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?$/i.test(value) &&
    Number.isFinite(Number(value)) && Math.abs(Number(value)) < 4096;
}

function validateFireplace(recipe, originX, originZ) {
  const fail = () => { throw httpError(422, 'buy-fireplace-invalid-recipe'); };
  if (!recipe || recipe.length > 256 * 1024) fail();
  const fields = wireTokens(recipe, 24 * 12 + 1);
  if (!/^(?:[1-9]|1\d|2[0-4])$/.test(fields[0])) fail();
  const count = Number(fields[0]);
  let next = 1, roots = 0;
  for (let i = 0; i < count; i++) {
    const role = fields[next++];
    if (role === 'root') { roots++; continue; }
    if (role !== 'part') fail();
    const [type, group, instance, level, x, y, z, fx, fy, fz, style] = fields.slice(next, next + 11);
    next += 11;
    if (type !== '832458525' || !unsigned(instance) ||
      !/^-?\d{1,2}$/.test(level) || Number(level) < -7 || Number(level) > 5 ||
      ![x,y,z,fx,fy,fz].every(validCoordinate) || style === undefined || style.length > 131072 ||
      (Number(x) - Number(originX)) ** 2 + (Number(z) - Number(originZ)) ** 2 > 16) fail();
    unsigned(group, 0xffffffffn);
    const direction = Number(fx) ** 2 + Number(fy) ** 2 + Number(fz) ** 2;
    if (direction < 0.8 || direction > 1.2) fail();
  }
  if (roots !== 1 || next !== fields.length) fail();
}

function readPlacement(payload, event, previous) {
  const fields = wireTokens(payload, 20);
  const [version, sim, revision, id, lot, mode, type, group, instance, level, x, y, z, fx, fy, fz, style, fireplace] = fields;
  const multipart = version === 'TS3BUY2';
  if (fields.length !== (multipart ? 18 : 17) || (!multipart && version !== 'TS3BUY1') ||
      sim !== event.sim || revision !== event.actor ||
      !unsigned(id) || !unsigned(lot) || !['new', 'base', 'remove'].includes(mode) ||
      !unsigned(type, 0xffffffffn) || !unsigned(instance) ||
      !/^-?\d{1,2}$/.test(level) || Number(level) < -5 || Number(level) > 10 ||
      ![x, y, z, fx, fy, fz].every(validCoordinate) || style.length > 131072)
    throw httpError(422, 'buy-placement-invalid-record');
  unsigned(group, 0xffffffffn);
  const created = (BigInt(id) & ~0xffffffffffn) === 0x5453420000000000n;
  if ((mode === 'new' && !created) || (mode === 'base' && created))
    throw httpError(422, 'buy-placement-invalid-object-namespace');
  const direction = Number(fx) ** 2 + Number(fy) ** 2 + Number(fz) ** 2;
  if (direction < 0.8 || direction > 1.2) throw httpError(422, 'buy-placement-invalid-orientation');
  if (multipart) {
    if (mode === 'remove') throw httpError(422, 'buy-fireplace-invalid-recipe');
    validateFireplace(fireplace, x, z);
  }
  const prior = previous.get(id);
  if (prior && (prior.lot !== lot || prior.type !== type || prior.group !== group || prior.instance !== instance))
    throw httpError(422, 'buy-placement-object-mismatch');
  if (prior?.mode === 'remove' && mode !== 'remove') return null;
  if (!prior && previous.size >= 8192) throw httpError(422, 'buy-placement-room-limit');
  return {id, lot, mode, type, group, instance, event};
}

module.exports = {LiveBuyPlacement, readPlacement};
