const fs = require('node:fs');
const path = require('node:path');
const {wireTokens, wireHash} = require('./network-artifact-store');

const room = path.resolve(process.argv[2]);
const session = JSON.parse(fs.readFileSync(path.join(room, 'session.json'), 'utf8'));

for (const player of session.players) {
  const logPath = fs.existsSync(player.logFile) ? player.logFile :
    path.join(player.cache, 'diagnostics', 'TS3MultiplayerObservation.log');
  if (!fs.existsSync(logPath)) continue;
  const log = fs.readFileSync(logPath, 'utf8').split(/\r?\n/);
  console.log(player.id, log.filter(line => /buy placement|build mode (entered|exited)|paused=True/.test(line)).slice(-20).join('\n'));
  const samples = log.flatMap(line => {
    const found = /native buy trial sample ticks=(\d+) paused=(True|False) speed=(\w+)/.exec(line);
    return found ? [{ticks: Number(found[1]), paused: found[2] === 'True', speed: found[3]}] : [];
  });
  if (samples.length) console.log('clock', {samples: samples.length, first: samples[0], last: samples.at(-1),
    pausedSamples: samples.filter(sample => sample.paused).length});
  const directory = path.join(player.cache, 'actions');
  if (!fs.existsSync(directory)) continue;
  for (const name of fs.readdirSync(directory).filter(name => /^buy-\d+-\d+\.wire$/.test(name)).sort()) {
    const fields = wireTokens(fs.readFileSync(path.join(directory, name), 'utf8'));
    console.log('placement', {revision: fields[2], object: fields[3], mode: fields[5], level: fields[9],
      position: fields.slice(10, 13), forward: fields.slice(13, 16),
      design: fields[16] ? wireHash(fields[16]) : null});
  }
}
