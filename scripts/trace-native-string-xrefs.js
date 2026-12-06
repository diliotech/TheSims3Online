const fs = require('node:fs');
const file = process.argv[2];
const needle = process.argv[3];
if (!file || !needle) throw new Error('usage: trace-native-string-xrefs.js file string');
const data = fs.readFileSync(file);
const pe = data.readUInt32LE(0x3c);
const count = data.readUInt16LE(pe + 6);
const opt = pe + 24;
const imageBase = data.readUInt32LE(opt + 28);
const sectionTable = opt + data.readUInt16LE(pe + 20);
const sections = [];
for (let i = 0; i < count; ++i) {
  const at = sectionTable + i * 40;
  sections.push({name: data.toString('ascii', at, at + 8).replaceAll('\0', ''),
    rva: data.readUInt32LE(at + 12), raw: data.readUInt32LE(at + 20), size: data.readUInt32LE(at + 16)});
}
const source = data.indexOf(Buffer.from(needle + '\0', 'ascii'));
if (source < 0) throw new Error(`not found: ${needle}`);
const owner = sections.find(s => source >= s.raw && source < s.raw + s.size);
if (!owner) throw new Error('string is outside sections');
const va = imageBase + owner.rva + source - owner.raw;
const pointer = Buffer.alloc(4); pointer.writeUInt32LE(va);
console.log(`${needle} file=0x${source.toString(16)} va=0x${va.toString(16)}`);
for (const s of sections) {
  if (s.name !== '.text') continue;
  let at = s.raw;
  while ((at = data.indexOf(pointer, at)) >= 0 && at < s.raw + s.size) {
    const rva = s.rva + at - s.raw;
    console.log(`xref file=0x${at.toString(16)} va=0x${(imageBase + rva).toString(16)} bytes=${data.subarray(at - 6, at + 8).toString('hex')}`);
    at += 4;
  }
}
