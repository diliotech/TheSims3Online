// Disposable carSedan PMA probe. Never embed this asset in the normal package.
const fs = require('node:fs');
const path = require('node:path');

const name = 'o_codexNativeMotionTrial';
const destination = path.join(__dirname, 'assets', 'drive-native-motion-trial.animation');
const frames = Array.from({ length: 31 }, (_, frame) => frame);
const mask64 = 0xffffffffffffffffn;

function hash32(value) {
  let hash = 0x811c9dc5;
  for (const byte of Buffer.from(value.toLowerCase(), 'ascii')) {
    hash = Math.imul(hash, 0x01000193) >>> 0;
    hash = (hash ^ byte) >>> 0;
  }
  return hash;
}
function hash64(value) {
  let hash = 0xcbf29ce484222325n;
  for (const byte of Buffer.from(value.toLowerCase(), 'ascii')) {
    hash = (hash * 0x100000001b3n) & mask64;
    hash ^= BigInt(byte);
  }
  return hash & 0x7fffffffffffffffn;
}
class Writer {
  constructor() { this.buffer = Buffer.alloc(2048); this.offset = 0; }
  reserve(size) { while (this.offset + size > this.buffer.length) {
    const next = Buffer.alloc(this.buffer.length * 2); this.buffer.copy(next); this.buffer = next;
  } }
  bytes(value) { this.reserve(value.length); Buffer.from(value).copy(this.buffer, this.offset); this.offset += value.length; }
  u8(value) { this.reserve(1); this.buffer.writeUInt8(value, this.offset++); }
  u16(value) { this.reserve(2); this.buffer.writeUInt16LE(value, this.offset); this.offset += 2; }
  u32(value) { this.reserve(4); this.buffer.writeUInt32LE(value >>> 0, this.offset); this.offset += 4; }
  f32(value) { this.reserve(4); this.buffer.writeFloatLE(value, this.offset); this.offset += 4; }
  zstr(value) { this.bytes(Buffer.from(value, 'ascii')); this.u8(0); }
  pointer(relative = false) { const at = this.offset; this.u32(0); return () => this.buffer.writeUInt32LE(this.offset - (relative ? at : 0), at); }
  align() { while (this.offset % 4) this.u8(0x7e); }
  finish() { return this.buffer.subarray(0, this.offset); }
}

function writeClip() {
  const writer = new Writer();
  writer.bytes('_pilC3S_'); writer.u32(2); writer.u32(0); writer.f32(1 / 30);
  writer.u16(31); writer.u16(0x6c73); writer.u32(3); writer.u32(0);
  const curves = writer.pointer(), frameData = writer.pointer();
  const namePointer = writer.pointer(), sourcePointer = writer.pointer();
  curves();
  const tracks = [
    { bone: 'b__ROOT__', kind: 'rotation', count: 1 },
    { bone: 'b_ROOT_bind__', kind: 'rotation', count: 1 },
    { bone: 'b_ROOT_bind__', kind: 'position', count: frames.length },
  ];
  for (const track of tracks) {
    track.pointer = writer.pointer(); writer.u32(hash32(track.bone));
    writer.f32(track.kind === 'position' ? 1 : 0.5);
    writer.f32(track.kind === 'position' ? -1 : -0.5);
    writer.u16(track.count); writer.u8(track.kind === 'position' ? 0x12 : 0x14);
    writer.u8(track.kind === 'position' ? 1 : 2);
  }
  namePointer(); writer.zstr(name);
  sourcePointer(); writer.zstr('codex-disposable-carSedan-PMA');
  frameData();
  for (const track of tracks) {
    track.pointer();
    if (track.kind === 'rotation') {
      // Parent-relative identity orientation for both car root joints.
      writer.u16(0); writer.u16(8);
      for (let axis = 0; axis < 4; axis++) writer.u16(4095);
      continue;
    }
    for (const frame of frames) {
      // One metre of local +Z travel in one second, no lateral/vertical offset.
      // PMA may rescale this against the requested two-metre end point.
      const z = frame / 30;
      const normalized = (z - 1) / -1;
      writer.u16(frame); writer.u16(normalized < 0 ? 4 : 0);
      const zero = 1023; // (0-offset)/scale == 1
      writer.u32(zero | (zero << 10) | (Math.floor(Math.abs(normalized) * 1023) << 20));
    }
  }
  return writer.finish();
}

function writeResource(clip) {
  const writer = new Writer();
  writer.u32(0x6b20c4f3); writer.u32(0); writer.u32(clip.length);
  const clipPointer = writer.pointer(true), ikPointer = writer.pointer(true);
  const actorPointer = writer.pointer(true), eventPointer = writer.pointer(true);
  writer.u32(0); writer.u32(0); const vectorPointer = writer.pointer(true);
  writer.bytes(Buffer.alloc(16));
  clipPointer(); writer.bytes(clip); writer.align();
  ikPointer(); writer.u32(0); writer.align();
  actorPointer(); writer.zstr('x'); writer.align();
  eventPointer(); writer.bytes('=CE='); writer.u32(0x103);
  writer.u32(0); writer.u32(0); writer.u32(0); writer.align();
  vectorPointer(); writer.f32(0); writer.f32(0); writer.f32(0); writer.f32(1);
  return writer.finish();
}

function verify(resource) {
  const u16 = at => resource.readUInt16LE(at), u32 = at => resource.readUInt32LE(at);
  const ptr = at => at + u32(at), clipAt = ptr(12), clipEnd = clipAt + u32(8);
  if (u32(0) !== 0x6b20c4f3 || u32(4) !== 0 || clipAt !== 56 ||
      resource.toString('ascii', clipAt, clipAt + 8) !== '_pilC3S_' ||
      u32(clipAt + 8) !== 2 || u16(clipAt + 20) !== 31 ||
      u32(clipAt + 24) !== 3 || ptr(16) < clipEnd) throw Error('Invalid resource or clip header');
  const curves = clipAt + u32(clipAt + 32), data = clipAt + u32(clipAt + 36);
  const clipName = clipAt + u32(clipAt + 40);
  if (resource.toString('ascii', clipName, resource.indexOf(0, clipName)) !== name) throw Error('Wrong clip name');
  const expected = [
    [hash32('b__ROOT__'), 1, 0x14, 2],
    [hash32('b_ROOT_bind__'), 1, 0x14, 2],
    [hash32('b_ROOT_bind__'), 31, 0x12, 1],
  ];
  for (let i = 0; i < expected.length; i++) {
    const at = curves + i * 20, [bone, count, flags, type] = expected[i];
    if (u32(at + 4) !== bone || u16(at + 16) !== count || resource[at + 18] !== flags ||
        resource[at + 19] !== type) throw Error(`Track ${i} metadata mismatch`);
    const position = clipAt + u32(at);
    if (position !== data + i * 12) {
      if (!(i === 2 && position === data + 24)) throw Error(`Track ${i} frame pointer mismatch`);
    }
  }
  const position = clipAt + u32(curves + 40), offset = resource.readFloatLE(curves + 48);
  const scale = resource.readFloatLE(curves + 52);
  for (const frame of frames) {
    const at = position + frame * 8, packed = u32(at + 4), signs = u16(at + 2);
    const z = ((packed >>> 20) & 1023) / 1023 * (signs & 4 ? -1 : 1) * scale + offset;
    if (u16(at) !== frame || Math.abs(z - frame / 30) > 0.002) throw Error(`Frame ${frame} failed round trip`);
  }
  if (position + frames.length * 8 !== clipEnd) throw Error('Trailing clip bytes');
  return { file: destination, type: '0x6B20C4F3', group: 0,
    instance: '0x' + hash64(name).toString(16).padStart(16, '0'), bytes: resource.length,
    rootPositionBone: 'b_ROOT_bind__', localTravelMetres: 1, frames: 31, fps: 30 };
}

const resource = writeResource(writeClip());
const details = verify(resource);
if (process.argv.includes('--write')) fs.writeFileSync(destination, resource);
if (fs.existsSync(destination) && !fs.readFileSync(destination).equals(resource))
  throw Error('Existing native motion trial asset differs');
process.stdout.write(`${JSON.stringify(details)}\n`);
