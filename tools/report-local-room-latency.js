const fs = require('node:fs');
const path = require('node:path');
const {readLog} = require('./action-latency');
const {PlayerSimBase} = require('./event-relay');

const fields = ['captureToSendMs', 'sendToCommitMs', 'captureToCommitMs', 'commitToStartMs'];
const logName = 'TS3MultiplayerObservation.log';
const json = file => JSON.parse(fs.readFileSync(file, 'utf8'));

function summarize(actions, slot) {
  const sim = String(PlayerSimBase + BigInt(slot));
  const stats = {};
  for (const field of fields) {
    const eligible = field === 'commitToStartMs' ? actions : actions.filter(row => row.sim === sim);
    const values = eligible.map(row => row[field]).filter(Number.isFinite).sort((a, b) => a - b);
    const quantile = fraction => values[Math.ceil(fraction * values.length) - 1] ?? null;
    stats[field] = {samples: values.length, missing: eligible.length - values.length,
      notApplicable: actions.length - eligible.length, p50: quantile(.5), p95: quantile(.95), max: quantile(1)};
  }
  return stats;
}

function elapsed(start, end) {
  if (!start || !end) return null;
  // Offset-free stamps are written by DateTime.Now on this one Windows host.
  return Date.parse(end.replace(' ', 'T')) - Date.parse(start.replace(' ', 'T'));
}

async function readClient(session, initial) {
  const id = path.basename(path.dirname(path.dirname(initial.cache)));
  const slot = Number(initial.id.replace('player-', ''));
  if (!/^\d+$/.test(id) || ![1, 2].includes(slot) || path.basename(initial.cache) !== session.sessionId)
    throw Error('Unexpected player cache or slot.');
  const home = path.dirname(path.dirname(initial.cache));
  const allActions = [], incarnations = [];
  const entries = fs.existsSync(home) ? fs.readdirSync(home, {withFileTypes: true}) : [];
  const directories = entries.filter(entry => entry.isDirectory() && /^incarnation-[1-9]\d*$/.test(entry.name))
    .map(entry => Number(entry.name.slice('incarnation-'.length))).sort((a, b) => a - b);
  for (const incarnation of directories) {
    const cache = path.join(home, 'incarnation-' + incarnation, session.sessionId);
    if (!fs.existsSync(cache)) continue;
    const manifestFile = path.join(cache, 'client-manifest.json');
    const item = {incarnation, source: 'missing', log: null, actionsSeen: 0, first: null, ready: null,
      last: null, fatal: null, logSpanMs: null, clockWentBack: false, stagesMs: summarize([], slot)};
    incarnations.push(item);
    if (!fs.existsSync(manifestFile)) continue;
    const manifest = json(manifestFile);
    if (String(manifest.playerId) !== id || manifest.slot !== slot || manifest.incarnation !== incarnation ||
        manifest.room !== session.room || manifest.sessionId !== session.sessionId) throw Error('Client manifest and room identity disagree.');
    const archive = path.join(cache, 'diagnostics', logName);
    const live = path.join(path.dirname(path.dirname(manifest.saveDirectory)), logName);
    let file = fs.existsSync(archive) ? archive : live;
    let sample;
    try { sample = await readLog(file); }
    catch (error) {
      // The launcher moves evidence from the runtime to the cache on exit.
      if (error.code !== 'ENOENT') throw error;
      if (file === archive || !fs.existsSync(archive)) continue;
      file = archive;
      sample = await readLog(file);
    }
    const {first, last, ready, fatal, clockWentBack, actions} = sample;
    item.source = file === archive ? 'archive' : 'runtime';
    item.log = file;
    Object.assign(item, {first, last, ready, fatal, clockWentBack, actionsSeen: actions.length, stagesMs: summarize(actions, slot),
      logSpanMs: clockWentBack ? null : elapsed(first, last)});
    for (const row of actions) allActions.push(row);
  }
  return {slot, playerId: id, actionsSeen: allActions.length, stagesMs: summarize(allActions, slot), incarnations};
}

async function report(directory) {
  const session = json(path.join(directory, 'session.json'));
  if (session.transport !== 'local TCP' || !/^[\w-]+$/.test(session.sessionId) ||
      session.players.length !== 2 || new Set(session.players.map(p => p.id)).size !== 2)
    throw Error('Choose a room from the isolated two-window local test.');
  const clients = await Promise.all(session.players.map(player => readClient(session, player)));
  clients.sort((a, b) => a.slot - b.slot);
  const windows = [];
  for (const left of clients[0].incarnations) for (const right of clients[1].incarnations) {
    if (!left.ready || !right.ready || left.clockWentBack || right.clockWentBack) continue;
    const from = left.ready > right.ready ? left.ready : right.ready;
    const leftEnd = left.fatal || left.last, rightEnd = right.fatal || right.last;
    const until = leftEnd < rightEnd ? leftEnd : rightEnd;
    if (until > from) windows.push({incarnations: [left.incarnation, right.incarnation], from, until, durationMs: elapsed(from, until)});
  }
  // Union the ready-to-last-log intersections. An overlapping log cannot count twice.
  const union = [];
  for (const interval of windows.sort((a, b) => a.from.localeCompare(b.from))) {
    const previous = union.at(-1);
    if (previous && interval.from <= previous.until) {
      if (interval.until > previous.until) previous.until = interval.until;
    } else union.push({from: interval.from, until: interval.until});
  }
  const hasReadyEvidence = clients.every(client => client.incarnations.some(item => item.ready && !item.clockWentBack));
  return {room: session.room, sessionId: session.sessionId, topology: 'two game processes on one PC',
    statistic: 'nearest-rank milliseconds over observed commands; capture is the local game queue',
    coverage: 'Intersection of stage 5 through the first fatal error or last observed timestamp per incarnation on this host. Gaps within a log do not establish continuous play.',
    readyLogOverlapMs: hasReadyEvidence ? union.reduce((sum, i) => sum + elapsed(i.from, i.until), 0) : null, windows, clients};
}
if (require.main === module) {
  const [directory, output] = process.argv.slice(2);
  if (!directory) { console.error('Usage: node tools/report-local-room-latency.js ROOM_DIRECTORY [REPORT.json]'); process.exitCode = 1; }
  else report(path.resolve(directory)).then(data => {
    const result = JSON.stringify(data, null, 2) + '\n';
    if (output) fs.writeFileSync(output, result); else process.stdout.write(result);
  }).catch(error => { console.error(error.message); process.exitCode = 1; });
}
module.exports = {report};
