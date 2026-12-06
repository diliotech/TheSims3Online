const fs = require('node:fs');
const path = require('node:path');
const readline = require('node:readline');

async function readLog(file) {
  const actions = new Map();
  let first = null, last = null, ready = null, fatal = null, clockWentBack = false;
  const lines = readline.createInterface({input: fs.createReadStream(file, 'utf8'), crlfDelay: Infinity});
  for await (const line of lines) {
    const stamp = /^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}) /.exec(line);
    if (stamp) {
      if (last !== null && stamp[1] < last) clockWentBack = true;
      first ??= stamp[1]; last = stamp[1];
      if (!fatal && line.endsWith(' launcher stage=5')) ready ??= last;
      if (line.startsWith(' FATAL code=', stamp[1].length)) fatal ??= last;
    }
    const match = / rich (capture|command sent|command (?:server|remote)-committed|command local-start) sim=(\d+) id=(\d+) tick=(\d+)/.exec(line);
    if (!match) continue;
    const [, phase, sim, command, tick] = match;
    const key = sim + ':' + command;
    if (!actions.has(key)) actions.set(key, {sim, command});
    actions.get(key)[phase] ??= Number(tick);
  }
  const duration = (start, end) => {
    if (start === undefined || end === undefined) return null;
    const elapsed = (end - start) >>> 0;
    return elapsed > 0x7fffffff ? null : elapsed;
  };
  const rows = [...actions.values()].map(row => {
    const commit = row['command server-committed'] ?? row['command remote-committed'];
    return {sim: row.sim, command: row.command, captureToSendMs: duration(row.capture, row['command sent']),
      sendToCommitMs: duration(row['command sent'], commit), captureToCommitMs: duration(row.capture, commit),
      commitToStartMs: duration(commit, row['command local-start'])};
  });
  return {actions: rows, first, last, ready, fatal, clockWentBack};
}

async function measure(file) { return (await readLog(file)).actions; }

async function archive(logFile) {
  if (!logFile) return;
  const rows = await measure(logFile);
  await fs.promises.writeFile(path.join(path.dirname(logFile), 'action-latency.json'),
    JSON.stringify(rows, null, 2) + '\n');
}
if (require.main === module) measure(process.argv[2]).then(rows => console.log(JSON.stringify(rows, null, 2)))
  .catch(error => { console.error(error.message); process.exitCode = 1; });
module.exports = {measure, readLog, archive};
