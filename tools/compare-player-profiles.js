const fs = require('node:fs');
const readline = require('node:readline');

const record = /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} profile-state session=([\w-]+) reporter=([12]) phase=(ready|drain|action) source=(\d+) id=(\d+) order=(\d+) slot=([12]) generations=(\d+,\d+) domain=(skills|traits|career) hash=([A-F0-9]{16}) values=(\S*)$/;

async function readSamples(lines) {
  const samples = new Map(), reporters = new Set();
  for await (const line of lines) {
    const match = record.exec(line);
    if (!match) continue;
    const [, session, reporter, phase, source, id, order, slot, generations, domain, hash, values] = match;
    reporters.add(reporter);
    const key = [session, phase, source, id, order, slot, generations, domain].join('/');
    const previous = samples.get(key);
    samples.set(key, {session, phase, source, id, order, slot, generations, domain, hash, values,
      ambiguous: previous !== undefined && (previous.ambiguous || previous.hash !== hash)});
  }
  if (reporters.size > 1) throw Error('Each input must contain a single game process.');
  return {reporter: [...reporters][0], samples};
}

function compare(left, right) {
  if (left.reporter && left.reporter === right.reporter) throw Error('Choose logs from distinct player slots.');
  let compared = 0, unpaired = 0, ambiguous = 0;
  const differences = [];
  for (const key of new Set([...left.samples.keys(), ...right.samples.keys()])) {
    const first = left.samples.get(key), second = right.samples.get(key);
    if (!first || !second) { ++unpaired; continue; }
    if (first.ambiguous || second.ambiguous) { ++ambiguous; continue; }
    ++compared;
    if (first.hash !== second.hash) {
      const {session, phase, source, id, order, slot, generations, domain} = first;
      differences.push({session, phase, source, id, order, slot, generations, domain,
        replicas: {[left.reporter]: {hash: first.hash, values: first.values},
          [right.reporter]: {hash: second.hash, values: second.values}}});
    }
  }
  return {status: differences.length ? 'differences-observed' : compared ? 'matched-pairs' : 'insufficient-evidence',
    compared, unpaired, ambiguous, differences};
}

if (require.main === module) {
  const files = process.argv.slice(2);
  if (files.length !== 2) { console.error('Usage: node tools/compare-player-profiles.js <first-game.log> <second-game.log>'); process.exitCode = 1; }
  else Promise.all(files.map(file => readSamples(readline.createInterface({input: fs.createReadStream(file, 'utf8'), crlfDelay: Infinity}))))
    .then(([left, right]) => console.log(JSON.stringify(compare(left, right), null, 2)))
    .catch(error => {console.error(error.message); process.exitCode = 1;});
}
module.exports = {compare, readSamples};
