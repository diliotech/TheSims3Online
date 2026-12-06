const fs = require('node:fs');

const file = process.argv[2];
const name = process.argv[3];
if (!file || !name) throw new Error('usage: inspect-native-icall.js exe name');
const bytes = fs.readFileSync(file);
const pe = bytes.readUInt32LE(0x3c);
const sectionTable = pe + 24 + bytes.readUInt16LE(pe + 20);
const imageBase = bytes.readUInt32LE(pe + 24 + 28);
const sections = [];
for (let i = 0; i < bytes.readUInt16LE(pe + 6); i++) {
  const at = sectionTable + i * 40;
  sections.push({ name: bytes.toString('ascii', at, at + 8).replaceAll('\0', ''),
    rva: bytes.readUInt32LE(at + 12), size: bytes.readUInt32LE(at + 16), raw: bytes.readUInt32LE(at + 20) });
}
const fileOffset = bytes.indexOf(Buffer.from(name + '\0', 'ascii'));
if (fileOffset < 0) throw new Error(`not found: ${name}`);
const source = sections.find(section => fileOffset >= section.raw && fileOffset < section.raw + section.size);
const va = imageBase + source.rva + fileOffset - source.raw;
const pointer = Buffer.alloc(4); pointer.writeUInt32LE(va);
console.log(`name=${name} file=0x${fileOffset.toString(16)} va=0x${va.toString(16)}`);
for (const section of sections) {
  let at = section.raw;
  const end = section.raw + section.size;
  while ((at = bytes.indexOf(pointer, at)) >= 0 && at < end) {
    const pos = at - 16;
    const values = [];
    for (let i = pos; i <= at + 20; i += 4) values.push(`0x${bytes.readUInt32LE(i).toString(16)}`);
    console.log(`${section.name} file=0x${at.toString(16)} va=0x${(imageBase + section.rva + at - section.raw).toString(16)} nearby=${values.join(' ')}`);
    at += 4;
  }
}
