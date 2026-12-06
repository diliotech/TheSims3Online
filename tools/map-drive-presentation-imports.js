// Locate the camera and object entry points named by ScriptCore in the installed
// TS3W image. This reads PE data from disk without starting or modifying TS3.
const fs = require('node:fs');
const executable = process.argv[2];
if (!executable) throw Error('Pass the path of the installed TS3W.exe');
const pe = fs.readFileSync(executable);
const nt = pe.readUInt32LE(0x3c), opt = nt + 24;
if (pe.toString('ascii', nt, nt + 2) !== 'PE' || pe.readUInt16LE(opt) !== 0x10b)
  throw Error('Expected a 32-bit PE image');
const base = pe.readUInt32LE(opt + 28), sections = [];
for (let i = 0; i < pe.readUInt16LE(nt + 6); i++) {
  const p = opt + pe.readUInt16LE(nt + 20) + i * 40;
  sections.push({ name: pe.toString('ascii', p, p + 8).replace(/\0/g, ''),
    rva: pe.readUInt32LE(p + 12), size: pe.readUInt32LE(p + 16), offset: pe.readUInt32LE(p + 20) });
}
function address(offset) {
  const section = sections.find(s => s.offset <= offset && offset < s.offset + s.size);
  return section ? base + section.rva + offset - section.offset : 0;
}
function hex(value) { return '0x' + value.toString(16); }
const code = sections.find(section => section.name === '.text');
if (!code) throw Error('Executable code section not found');
function inCode(va) { return va >= base + code.rva && va < base + code.rva + code.size; }
const names = ['Camera_SetPositionAndTarget', 'Camera_GetPosition', 'Camera_Lock',
  'Camera_EnableHouseboatFollow', 'Camera_EnableObjectFollow', 'Camera_DisableObjectFollow',
  'Objects_GetDisplayPosition', 'Objects_GetPosition', 'Objects_SetPosition', 'Objects_SetTransform',
  'World_GetObjectScreenSpacePosImpl', 'Slots_GetPositionOfSlotImpl', 'Objects_GetLotId',
  'World_GetWorldToHouseboatDisplayPositionImpl', 'World_GetHouseboatParentImpl'];
for (const name of process.argv.length > 3 ? process.argv.slice(3) : names) {
  const hit = pe.indexOf(Buffer.from(name + '\0', 'ascii'));
  if (hit < 0) continue;
  const start = pe.lastIndexOf(0, hit - 1) + 1;
  const target = Buffer.alloc(4);
  target.writeUInt32LE(address(start));
  const refs = [];
  for (let ref = pe.indexOf(target); ref >= 0; ref = pe.indexOf(target, ref + 4)) {
    const fn = pe.readUInt32LE(ref - 4);
    if (ref % 4 === 0 && inCode(fn) && inCode(pe.readUInt32LE(ref + 4)))
      refs.push({ tableSlot: hex(address(ref)), function: hex(fn) });
  }
  console.log(JSON.stringify({ name: pe.toString('ascii', start, hit + name.length),
    address: hex(address(start)), refs }));
}
