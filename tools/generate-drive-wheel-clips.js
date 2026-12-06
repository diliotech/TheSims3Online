// Standalone wheel animation assets for the carSedan RIG. The CLIP layout
// follows https://github.com/garthand/s3py/blob/main/s3py/animation/__init__.py
// This tool does not modify EA resources or install a package.
const fs = require('node:fs');
const path = require('node:path');

const directory = path.join(__dirname, 'assets');
const rig = JSON.parse(fs.readFileSync(path.join(directory, 'drive-wheel-rig.json'), 'utf8'));
const frameNumbers = [0, 2, 4, 6, 8, 10, 12, 14, 16];
const clipNames = {
  forward: 'o_codexDriveWheelForward',
  reverse: 'o_codexDriveWheelReverse',
  stop: 'o_codexDriveWheelStop',
};
for (const direction of ['forward', 'reverse', 'stop'])
  for (const steer of [-2, -1, 1, 2])
    clipNames[`${direction}-${steer}`] = `o_codexDriveWheel_${direction}_${steer}`;
const mask64 = 0xffffffffffffffffn;

function fnv32(value) {
  let hash = 0x811c9dc5;
  for (const byte of Buffer.from(value.toLowerCase(), 'ascii')) {
    hash = Math.imul(hash, 0x01000193) >>> 0;
    hash = (hash ^ byte) >>> 0;
  }
  return hash;
}
function fnv64(value) {
  let hash = 0xcbf29ce484222325n;
  for (const byte of Buffer.from(value.toLowerCase(), 'ascii')) {
    hash = (hash * 0x100000001b3n) & mask64;
    hash ^= BigInt(byte);
  }
  return hash & 0x7fffffffffffffffn; // s3py ClipResource.create_key('o_*')
}
function rotateByQuaternion(vector, q) {
  const [x, y, z, w] = q;
  const cross = [y * vector[2] - z * vector[1], z * vector[0] - x * vector[2], x * vector[1] - y * vector[0]];
  const twice = cross.map(v => v * 2);
  const second = [y * twice[2] - z * twice[1], z * twice[0] - x * twice[2], x * twice[1] - y * twice[0]];
  return vector.map((v, i) => v + w * twice[i] + second[i]);
}
function validateRig() {
  if (rig.skeleton !== 'carSedan' || rig.rigResource !== '8EAF13DE-00000000-5EBF5C93ADFA462A') throw Error('Unexpected source RIG');
  const expected = ['front_R_wheelRotate', 'front_L_wheelRotate', 'rear_L_wheelRotate', 'rear_R_wheelRotate'];
  if (JSON.stringify(rig.joints.map(j => j.name)) !== JSON.stringify(expected)) throw Error('Unexpected wheel joints');
  for (const joint of rig.joints) {
    const q = joint.bindOrientation;
    if (!Array.isArray(q) || q.length !== 4 || q.some(v => !Number.isFinite(v)) ||
        Math.abs(q.reduce((sum, v) => sum + v * v, 0) - 1) > 0.001) throw Error(`Invalid bind quaternion: ${joint.name}`);
    // A bind rotation around X leaves the physical transverse axle in X.
    const axle = rotateByQuaternion([1, 0, 0], q);
    if (Math.abs(axle[0] - 1) > 0.0001 || Math.abs(axle[1]) > 0.0001 || Math.abs(axle[2]) > 0.0001)
      throw Error(`Bind pose needs a different local axle: ${joint.name}`);
    if (q.some((value, i) => Math.abs(value - rig.joints[0].bindOrientation[i]) > 0.0001))
      throw Error(`Wheel bind poses differ: ${joint.name}`);
  }
}

class Writer {
  constructor() { this.data = Buffer.alloc(1024); this.offset = 0; }
  reserve(size) { while (this.offset + size > this.data.length) {
    const next = Buffer.alloc(this.data.length * 2); this.data.copy(next); this.data = next;
  } }
  bytes(value) { this.reserve(value.length); Buffer.from(value).copy(this.data, this.offset); this.offset += value.length; }
  u8(value) { this.reserve(1); this.data.writeUInt8(value, this.offset++); }
  u16(value) { this.reserve(2); this.data.writeUInt16LE(value, this.offset); this.offset += 2; }
  u32(value) { this.reserve(4); this.data.writeUInt32LE(value >>> 0, this.offset); this.offset += 4; }
  f32(value) { this.reserve(4); this.data.writeFloatLE(value, this.offset); this.offset += 4; }
  zstr(value) { this.bytes(Buffer.from(value, 'ascii')); this.u8(0); }
  patch32(at, value) { this.data.writeUInt32LE(value >>> 0, at); }
  pointer(relative = false) { const at = this.offset; this.u32(0); return () => this.patch32(at, this.offset - (relative ? at : 0)); }
  align() { while (this.offset % 4) this.u8(0x7e); }
  finish() { return this.data.subarray(0, this.offset); }
}

function frames(direction, jointIndex = 0) {
  const match = /^(forward|reverse|stop)(?:-(-?\d))?$/.exec(direction);
  const motion = match[1], steer = jointIndex < 2 ? Number(match[2] || 0) : 0;
  const yaw = steer * 0.14 / 2;
  const bind = rig.joints[0].bindOrientation;
  const bindNorm = Math.hypot(...bind);
  const bindX = bind[0] / bindNorm, bindW = bind[3] / bindNorm;
  // s3py's exporter writes parent-relative pose orientation, including bind.
  // The wheel's bind and roll both rotate around X, so their product is exact.
  function pose(frame, index, sign) {
    const half = sign * index * Math.PI / 8;
    const sine = Math.sin(half), cosine = Math.cos(half);
    const x = bindX * cosine + bindW * sine, w = bindW * cosine - bindX * sine;
    return { frame, quaternion: [x * Math.cos(yaw), w * Math.sin(yaw),
      -x * Math.sin(yaw), w * Math.cos(yaw)] };
  }
  if (motion === 'stop') return [0, 2].map(frame => pose(frame, 0, 1));
  const sign = motion === 'forward' ? -1 : 1;
  return frameNumbers.map((frame, index) => pose(frame, index, sign));
}
function makeClip(direction) {
  const name = clipNames[direction], keys = frames(direction);
  const values = rig.joints.flatMap((_, index) => frames(direction, index).flatMap(key => key.quaternion));
  const offset = (Math.min(0, ...values) + Math.max(0, ...values)) / 2;
  const scale = (Math.min(0, ...values) - Math.max(0, ...values)) / 2 || 1;
  const writer = new Writer();
  writer.bytes('_pilC3S_'); writer.u32(2); writer.u32(0); writer.f32(1 / 30);
  writer.u16(keys.at(-1).frame + 1); writer.u16(0x6c73);
  writer.u32(rig.joints.length); writer.u32(0);
  const curves = writer.pointer(), frameData = writer.pointer(), namePtr = writer.pointer(), srcPtr = writer.pointer();
  curves();
  const framePtrs = [];
  for (const joint of rig.joints) {
    framePtrs.push(writer.pointer());
    writer.u32(fnv32(joint.name)); writer.f32(offset); writer.f32(scale);
    writer.u16(keys.length); writer.u8(0x14); writer.u8(2);
  }
  namePtr(); writer.zstr(name);
  srcPtr(); writer.zstr('codex-carSedan-wheel-' + direction);
  frameData();
  for (const [jointIndex, pointer] of framePtrs.entries()) {
    pointer();
    for (const key of frames(direction, jointIndex)) {
      writer.u16(key.frame);
      let signBits = 0;
      const values = key.quaternion.map((value, axis) => {
        const normalized = (value - offset) / scale;
        if (normalized < 0) signBits |= 1 << axis;
        return Math.min(4095, Math.floor(Math.abs(normalized) * 4095));
      });
      writer.u16(signBits);
      values.forEach(value => writer.u16(value));
    }
  }
  return writer.finish();
}
function makeResource(clip) {
  const writer = new Writer();
  writer.u32(0x6b20c4f3); writer.u32(0); writer.u32(clip.length);
  const clipPtr = writer.pointer(true), ikPtr = writer.pointer(true), actorPtr = writer.pointer(true);
  const eventPtr = writer.pointer(true);
  writer.u32(0); writer.u32(0);
  const vectorPtr = writer.pointer(true);
  writer.bytes(Buffer.alloc(16));
  clipPtr(); writer.bytes(clip); writer.align();
  ikPtr(); writer.u32(0); writer.align();
  actorPtr(); writer.zstr('x'); writer.align();
  eventPtr(); writer.bytes('=CE='); writer.u32(0x103); writer.u32(0); writer.u32(0); writer.u32(0); writer.align();
  vectorPtr(); writer.f32(0); writer.f32(0); writer.f32(0); writer.f32(1);
  return writer.finish();
}

function verify(resource, direction) {
  const u16 = at => resource.readUInt16LE(at), u32 = at => resource.readUInt32LE(at);
  const ptr = at => at + u32(at);
  if (u32(0) !== 0x6b20c4f3 || u32(4) !== 0) throw Error('Invalid CLIP resource');
  const clipAt = ptr(12), clipSize = u32(8), ikAt = ptr(16), actorAt = ptr(20), eventAt = ptr(24), vectorAt = ptr(36);
  if (clipAt !== 56 || clipAt + clipSize > ikAt || ikAt + 4 > actorAt || actorAt >= eventAt || eventAt + 20 > vectorAt || vectorAt + 16 !== resource.length)
    throw Error('Invalid resource offsets');
  if (resource.toString('ascii', clipAt, clipAt + 8) !== '_pilC3S_' || u32(clipAt + 8) !== 2 || u32(clipAt + 24) !== 4)
    throw Error('Invalid S3Clip header');
  const curveAt = clipAt + u32(clipAt + 32), frameAt = clipAt + u32(clipAt + 36);
  const nameAt = clipAt + u32(clipAt + 40), srcAt = clipAt + u32(clipAt + 44);
  const nameEnd = resource.indexOf(0, nameAt), srcEnd = resource.indexOf(0, srcAt);
  if (curveAt !== clipAt + 48 || nameAt !== curveAt + 80 || nameEnd < 0 || srcEnd < 0 ||
      resource.toString('ascii', nameAt, nameEnd) !== clipNames[direction] ||
      resource.toString('ascii', srcAt, srcEnd) !== 'codex-carSedan-wheel-' + direction || frameAt <= srcEnd)
    throw Error('Invalid clip metadata');
  const keys = frames(direction);
  for (let jointIndex = 0; jointIndex < rig.joints.length; jointIndex++) {
    const info = curveAt + 20 * jointIndex;
    const begin = clipAt + u32(info), end = begin + keys.length * 12;
    if (u32(info + 4) !== fnv32(rig.joints[jointIndex].name) || u16(info + 16) !== keys.length ||
        resource[info + 18] !== 0x14 || resource[info + 19] !== 2 ||
        begin !== frameAt + jointIndex * keys.length * 12 || end > clipAt + clipSize) throw Error('Invalid wheel track');
    const offset = resource.readFloatLE(info + 8), scale = resource.readFloatLE(info + 12);
    for (let i = 0; i < keys.length; i++) {
      const at = begin + i * 12, signs = u16(at + 2);
      const q = [0, 1, 2, 3].map(axis =>
        (u16(at + 4 + axis * 2) / 4095 * (signs & (1 << axis) ? -1 : 1)) * scale + offset);
      const expected = frames(direction, jointIndex);
      if (u16(at) !== keys[i].frame || q.some((value, axis) => Math.abs(value - expected[i].quaternion[axis]) > 0.0003))
        throw Error(`Wheel ${jointIndex} frame ${i} failed round trip`);
      if (i > 0 && q.reduce((sum, value, axis) => sum + value * expected[i - 1].quaternion[axis], 0) < 0)
        throw Error(`Wheel ${jointIndex} frame ${i} would take quaternion long path`);
    }
  }
  if (frameAt + rig.joints.length * keys.length * 12 !== clipAt + clipSize) throw Error('Trailing clip frame bytes');
  return {
    type: '0x6B20C4F3', group: '0x00000000', instance: '0x' + fnv64(clipNames[direction]).toString(16).padStart(16, '0'),
    bytes: resource.length, tracks: rig.joints.length, framesPerTrack: keys.length, durationSeconds: keys.at(-1).frame / 30,
  };
}

validateRig();
for (const direction of Object.keys(clipNames)) {
  const file = path.join(directory, `drive-wheel-${direction}.animation`);
  const buffer = makeResource(makeClip(direction));
  const result = verify(buffer, direction);
  if (process.argv.includes('--write') || !fs.existsSync(file)) fs.writeFileSync(file, buffer);
  if (fs.existsSync(file) && !fs.readFileSync(file).equals(buffer)) throw Error(`Existing ${direction} asset differs`);
  process.stdout.write(`${direction}: ${JSON.stringify(result)}${process.argv.includes('--write') ? ' written' : ''}\n`);
}
