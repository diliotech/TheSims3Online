const fs = require('node:fs');
const file = process.argv[2], va = Number(process.argv[3]);
if (!file || !Number.isFinite(va)) throw new Error('usage: read-native-va.js file va');
const data = fs.readFileSync(file);
const pe = data.readUInt32LE(0x3c), opt = pe + 24;
const imageBase = data.readUInt32LE(opt + 28);
const sectionTable = opt + data.readUInt16LE(pe + 20);
for (let i = 0; i < data.readUInt16LE(pe + 6); ++i) {
  const at = sectionTable + i * 40;
  const rva = data.readUInt32LE(at + 12), raw = data.readUInt32LE(at + 20);
  const size = data.readUInt32LE(at + 16), target = va - imageBase;
  if (target < rva || target >= rva + size) continue;
  const offset = raw + target - rva;
  console.log(`va=0x${va.toString(16)} file=0x${offset.toString(16)} float=${data.readFloatLE(offset)} uint=${data.readUInt32LE(offset)}`);
  process.exit(0);
}
throw new Error('VA outside sections');
