// Inspect only the server's committed manifest. Never emit return credentials.
const fs = require('node:fs');
const path = require('node:path');
const {wireTokens, containedPath} = require('./network-artifact-store');

function inventoryCounts(roomDirectory, slot = 1) {
  const room = JSON.parse(fs.readFileSync(path.join(roomDirectory, 'active-room.json'), 'utf8'));
  const player = room.players.find(record => record.slot === slot);
  const checkpoint = player?.checkpoint;
  if (!checkpoint) throw Error('No confirmed checkpoint for this slot.');
  const {manifestKey, generation} = checkpoint.inventory;
  const root = containedPath(roomDirectory, room.sessionId);
  const fields = wireTokens(fs.readFileSync(containedPath(path.join(root, 'artifacts'), manifestKey), 'utf8'));
  const count = Number(fields[6]);
  if (fields[0] !== 'TS3INV1' || fields[1] !== player.sim || fields[2] !== generation ||
      !Number.isSafeInteger(count) || count < 0 || fields.length !== 7 + count * 8) throw Error('Unexpected inventory manifest.');
  const fish = [];
  for (let i = 7; i < fields.length; i += 8) {
    if (/(?:\||\.)Fish$/.test(fields[i + 6])) fish.push({owner: fields[i], token: fields[i + 1], type: fields[i + 6]});
  }
  return {slot, incarnation: player.incarnation, checkpointIncarnation: checkpoint.incarnation,
    revision: checkpoint.revision, generation, items: count, fish};
}
if (require.main === module) console.log(JSON.stringify(inventoryCounts(path.resolve(process.argv[2]), Number(process.argv[3] || 1)), null, 2));
module.exports = {inventoryCounts};
