const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const assert = require('node:assert/strict');
const {report} = require('./report-local-room-latency');
const {PlayerSimBase} = require('./event-relay');

async function test() {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'ts3-room-latency-'));
  const sessionId = 'local-latency-fixture';
  const cache = (slot, incarnation) => path.join(dir, 'cache', String(slot + 100), 'incarnation-' + incarnation, sessionId);
  const session = {room: 'fixture', sessionId, transport: 'local TCP', players: [1, 2].map(slot => ({id: 'player-' + slot, cache: cache(slot, 1)}))};
  const sessionFile = path.join(dir, 'session.json');
  const sim = PlayerSimBase + 1n;
  const action = (id, stage, tick) => `rich ${stage} sim=${sim} id=${id} tick=${tick}`;
  function client(slot, incarnation, source, lines) {
    const folder = cache(slot, incarnation);
    const runtime = path.join(dir, 'runtime', slot + '-' + incarnation);
    fs.mkdirSync(folder, {recursive: true});
    fs.writeFileSync(path.join(folder, 'client-manifest.json'), JSON.stringify({room: session.room, sessionId, slot, incarnation,
      playerId: String(slot + 100), saveDirectory: path.join(runtime, 'Saves', sessionId + '.sims3')}));
    if (source === 'missing') return;
    const parent = source === 'archive' ? path.join(folder, 'diagnostics') : runtime;
    fs.mkdirSync(parent, {recursive: true});
    const log = lines.map(([second, rest]) => `2026-12-01 01:00:${String(second).padStart(2, '0')}.000 ${rest}`).join('\n');
    fs.writeFileSync(path.join(parent, 'TS3MultiplayerObservation.log'), log + '\n');
  }
  try {
    fs.writeFileSync(sessionFile, JSON.stringify(session));
    client(1, 1, 'archive', [[0, 'launcher stage=5'], [1, action(1, 'capture', 4294967286)], [2, action(1, 'command sent', 0)],
      [3, action(1, 'command server-committed', 20)], [4, action(1, 'command local-start', 25)], [8, action(2, 'capture', 200)],
      [8, 'FATAL code=INVENTORY_COMMAND_PREPARE'], [11, 'closing']]);
    client(1, 2, 'runtime', [[12, 'launcher stage=5'], [14, action(3, 'capture', 500)],
      [15, action(3, 'command sent', 530)], [19, action(3, 'command server-committed', 570)]]);
    client(2, 1, 'runtime', [[2, 'launcher stage=5'], [4, action(1, 'command remote-committed', 88)],
      [6, action(1, 'command local-start', 190)], [18, 'alive']]);
    client(2, 2, 'missing', []);
    const summary = await report(dir);
    assert.deepEqual(summary.windows.map(i => [i.incarnations, i.durationMs]), [[[1, 1], 6000], [[2, 1], 6000]]);
    assert.equal(summary.readyLogOverlapMs, 12000);
    const [a, b] = summary.clients;
    assert.deepEqual(a.incarnations.map(i => i.source), ['archive', 'runtime']);
    assert.deepEqual(a.stagesMs.captureToSendMs, {samples: 2, missing: 1, notApplicable: 0, p50: 10, p95: 30, max: 30});
    assert.deepEqual(b.stagesMs.captureToCommitMs, {samples: 0, missing: 0, notApplicable: 1, p50: null, p95: null, max: null});
    assert.equal(b.stagesMs.commitToStartMs.p50, 102);
    assert.equal(b.incarnations[1].source, 'missing');
    fs.writeFileSync(sessionFile, JSON.stringify({...session, transport: 'internet'}));
    await assert.rejects(report(dir), /isolated two-window/);
    console.log('Local room latency: live/archive, missing samples, owner/replica, reconnect gaps, tick wrap, quantiles and local timing scope passed.');
  } finally {
    if (path.dirname(dir) !== path.resolve(os.tmpdir()) || !path.basename(dir).startsWith('ts3-room-latency-')) throw Error('Unexpected fixture directory.');
    fs.rmSync(dir, {recursive: true, force: true});
  }
}
test().catch(error => { console.error(error); process.exitCode = 1; });
