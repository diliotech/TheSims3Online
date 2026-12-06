const fs = require('node:fs');
const path = require('node:path');

for (const name of ['FullBuild0', 'DeltaBuild0']) {
  const file = path.join(__dirname, '..', 'artifacts', 'rig-investigation', `${name}-carSedan.grannyrig`);
  const bytes = fs.readFileSync(file);
  console.log(name, 'size', bytes.length, 'header', bytes.subarray(0, 32).toString('hex'));
  for (const bone of ['front_R_wheelRotate', 'front_L_wheelRotate', 'rear_R_wheelRotate', 'rear_L_wheelRotate']) {
    const offset = bytes.indexOf(Buffer.from(bone, 'ascii'));
    let hash = 0x811c9dc5;
    for (const character of bone.toLowerCase()) hash = (Math.imul(hash, 0x1000193) ^ character.charCodeAt(0)) >>> 0;
    console.log(bone, 'hash', hash.toString(16).padStart(8, '0'), 'offset', offset,
      offset < 0 ? '' : bytes.subarray(Math.max(0, offset - 24), offset + bone.length + 16).toString('hex'));
  }
}
