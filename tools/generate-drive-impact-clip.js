// Minimal TS3 CLIP trial. Format follows garthand/s3py's Clip/ClipResource,
// https://github.com/garthand/s3py/blob/main/s3py/animation/__init__.py
// Generates a standalone .animation resource, never a package or EA override.
const fs = require('node:fs');
const path = require('node:path');

const inputFile = path.join(__dirname, 'assets', 'drive-front-impact.json');
const outputFile = path.join(__dirname, 'assets', 'drive-front-impact.animation');
const source = JSON.parse(fs.readFileSync(inputFile, 'utf8'));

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
    hash = (hash * 0x100000001b3n) & 0xffffffffffffffffn;
    hash ^= BigInt(byte);
  }
  return hash;
}

class Writer {
  constructor() { this.data = Buffer.alloc(512); this.offset = 0; }
  reserve(bytes) {
    while (this.offset + bytes > this.data.length) {
      const next = Buffer.alloc(this.data.length * 2);
      this.data.copy(next); this.data = next;
    }
  }
  bytes(value) { this.reserve(value.length); Buffer.from(value).copy(this.data, this.offset); this.offset += value.length; }
  u8(value) { this.reserve(1); this.data.writeUInt8(value, this.offset); this.offset++; }
  u16(value) { this.reserve(2); this.data.writeUInt16LE(value, this.offset); this.offset += 2; }
  u32(value) { this.reserve(4); this.data.writeUInt32LE(value >>> 0, this.offset); this.offset += 4; }
  f32(value) { this.reserve(4); this.data.writeFloatLE(value, this.offset); this.offset += 4; }
  zstr(value) { this.bytes(Buffer.from(value, 'ascii')); this.u8(0); }
  patch32(at, value) { this.data.writeUInt32LE(value >>> 0, at); }
  pointer(relative = false) { const at = this.offset; this.u32(0); return () => this.patch32(at, this.offset - (relative ? at : 0)); }
  align(fill = 0x7e) { while (this.offset % 4) this.u8(fill); }
  finish() { return this.data.subarray(0, this.offset); }
}

function validateInput() {
  if (!/^o_[A-Za-z0-9_]{5,}$/.test(source.name) || !/^[A-Za-z0-9_]+$/.test(source.joint)) throw new Error('Invalid clip or joint name');
  if (!/^[\x20-\x7e]+$/.test(source.actor) || !/^[\x20-\x7e]+$/.test(source.source)) throw new Error('Non-ASCII metadata');
  if (source.frameRate !== 30 || source.axis !== 'X') throw new Error('This prototype only supports 30 fps and local X');
  if (!Array.isArray(source.anglesDegrees) || source.anglesDegrees.length < 2) throw new Error('Need multiple frames');
  let last = -1;
  for (const { frame, degrees } of source.anglesDegrees) {
    if (!Number.isInteger(frame) || frame <= last || frame > 60 || !Number.isFinite(degrees) || Math.abs(degrees) > 3) throw new Error('Invalid or excessive frame angle');
    last = frame;
  }
  if (source.anglesDegrees[0].degrees !== 0 || source.anglesDegrees.at(-1).degrees !== 0) throw new Error('Animation must return to rest');
}

function frames() {
  return source.anglesDegrees.map(({ frame, degrees }) => {
    const halfAngle = degrees * Math.PI / 360;
    return { frame, quaternion: [Math.sin(halfAngle), 0, 0, Math.cos(halfAngle)] };
  });
}

function makeClip() {
  const keys = frames();
  const values = keys.flatMap(key => key.quaternion);
  const min = Math.min(0, ...values), max = Math.max(0, ...values);
  const curveOffset = (min + max) / 2;
  const scale = (min - max) / 2 || 1;
  const writer = new Writer();
  writer.bytes('_pilC3S_');
  writer.u32(2); writer.u32(0); writer.f32(1 / source.frameRate);
  writer.u16(keys.at(-1).frame + 1); writer.u16(0x6c73);
  writer.u32(1); writer.u32(0); // one quaternion curve; no indexed floats
  const curvePtr = writer.pointer();
  const framePtr = writer.pointer();
  const namePtr = writer.pointer();
  const sourcePtr = writer.pointer();
  curvePtr();
  const curveFramePtr = writer.pointer();
  writer.u32(fnv32(source.joint));
  writer.f32(curveOffset); writer.f32(scale);
  writer.u16(keys.length); writer.u8(0x14); writer.u8(2); // packed vector4 orientation
  namePtr(); writer.zstr(source.name);
  sourcePtr(); writer.zstr(source.source);
  framePtr(); curveFramePtr();
  for (const key of keys) {
    writer.u16(key.frame);
    let signs = 0;
    const packed = key.quaternion.map((value, index) => {
      const normalized = (value - curveOffset) / scale;
      if (normalized < 0) signs |= 1 << index;
      return Math.min(4095, Math.floor(Math.abs(normalized) * 4095));
    });
    writer.u16(signs);
    for (const value of packed) writer.u16(value);
  }
  return writer.finish();
}

function makeResource(clip) {
  const writer = new Writer();
  writer.u32(0x6b20c4f3); writer.u32(0); writer.u32(clip.length);
  const clipPtr = writer.pointer(true);
  const ikPtr = writer.pointer(true);
  const actorPtr = writer.pointer(true);
  const eventPtr = writer.pointer(true);
  writer.u32(0); writer.u32(0);
  const vectorPtr = writer.pointer(true);
  writer.bytes(Buffer.alloc(16));
  clipPtr(); writer.bytes(clip); writer.align();
  ikPtr(); writer.u32(0); writer.align();
  actorPtr(); writer.zstr(source.actor); writer.align();
  eventPtr(); writer.bytes('=CE='); writer.u32(0x103); writer.u32(0); writer.u32(0); writer.u32(0); writer.align();
  vectorPtr(); writer.f32(0); writer.f32(0); writer.f32(0); writer.f32(1);
  return writer.finish();
}

function readZstr(buffer, start, limit) {
  const end = buffer.indexOf(0, start);
  if (end < start || end >= limit) throw new Error('Unterminated string');
  return buffer.toString('ascii', start, end);
}

function verify(resource) {
  const u16 = at => resource.readUInt16LE(at);
  const u32 = at => resource.readUInt32LE(at);
  if (u32(0) !== 0x6b20c4f3 || u32(4) !== 0) throw new Error('CLIP resource header mismatch');
  const pointer = at => at + u32(at);
  const clipAt = pointer(12), ikAt = pointer(16), actorAt = pointer(20), eventAt = pointer(24), vectorAt = pointer(36);
  const clipSize = u32(8);
  if (clipAt !== 56 || clipAt + clipSize > ikAt || ikAt + 4 > actorAt || actorAt >= eventAt || eventAt + 20 > vectorAt || vectorAt + 16 !== resource.length) throw new Error('Resource section offsets mismatch');
  if (u32(ikAt) !== 0 || readZstr(resource, actorAt, eventAt) !== source.actor || resource.toString('ascii', eventAt, eventAt + 4) !== '=CE=' || u32(eventAt + 8) !== 0) throw new Error('Resource metadata mismatch');
  if (resource.toString('ascii', clipAt, clipAt + 8) !== '_pilC3S_' || u32(clipAt + 8) !== 2 || u32(clipAt + 24) !== 1 || u32(clipAt + 28) !== 0) throw new Error('S3Clip header mismatch');
  const curveAt = clipAt + u32(clipAt + 32);
  const frameAt = clipAt + u32(clipAt + 36);
  const nameAt = clipAt + u32(clipAt + 40);
  const srcAt = clipAt + u32(clipAt + 44);
  if (curveAt !== clipAt + 48 || frameAt >= clipAt + clipSize || nameAt <= curveAt || srcAt <= nameAt || readZstr(resource, nameAt, clipAt + clipSize) !== source.name || readZstr(resource, srcAt, clipAt + clipSize) !== source.source) throw new Error('S3Clip section offsets mismatch');
  const trackAt = clipAt + u32(curveAt);
  const jointHash = u32(curveAt + 4);
  const offset = resource.readFloatLE(curveAt + 8), scale = resource.readFloatLE(curveAt + 12);
  const count = u16(curveAt + 16);
  if (jointHash !== fnv32(source.joint) || count !== source.anglesDegrees.length || resource[curveAt + 18] !== 0x14 || resource[curveAt + 19] !== 2 || trackAt !== frameAt) throw new Error('Quaternion track mismatch');
  for (let i = 0; i < count; i++) {
    const at = frameAt + i * 12;
    const signBits = u16(at + 2);
    const q = [0, 1, 2, 3].map(axis => (u16(at + 4 + axis * 2) / 4095 * (signBits & (1 << axis) ? -1 : 1)) * scale + offset);
    const expected = frames()[i];
    if (u16(at) !== expected.frame || q.some((value, axis) => Math.abs(value - expected.quaternion[axis]) > 0.0003)) throw new Error(`Frame ${i} failed round-trip`);
  }
  if (frameAt + count * 12 !== clipAt + clipSize) throw new Error('Trailing frame data mismatch');
  return { bytes: resource.length, clipBytes: clipSize, jointHash: `0x${jointHash.toString(16)}`, frameCount: count,
    nameHash: `0x${fnv64(source.name).toString(16)}` };
}

validateInput();
const buffer = makeResource(makeClip());
const result = verify(buffer);
if (process.argv.includes('--write')) fs.writeFileSync(outputFile, buffer);
if (fs.existsSync(outputFile) && !fs.readFileSync(outputFile).equals(buffer)) throw new Error('Existing asset differs from generated bytes');
process.stdout.write(`CLIP trial validated ${JSON.stringify(result)}${process.argv.includes('--write') ? ' written' : ''}\n`);
